using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageGenerator.MAUI.Core.Domain.Services;
using ImageGenerator.MAUI.Infrastructure.Diagnostics;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.External.Vision;

/// <summary>One chat turn with images to a vision model: a system prompt, then the images and a text.</summary>
/// <param name="BaseUrlOrApiKey">The Ollama address for a local call, the OpenRouter key for a remote one.</param>
/// <param name="Base64Images">Raw base64, in the order the text calls them "image 1", "image 2", ….</param>
/// <param name="Purpose">How the HTTP log names the call, e.g. "image observation".</param>
internal sealed record VisionChatRequest(
    ModelProvider Provider,
    string ModelId,
    string BaseUrlOrApiKey,
    string SystemPrompt,
    string UserText,
    IReadOnlyList<string> Base64Images,
    VisionChatOptions Options,
    string Purpose);

/// <param name="NumCtx">Ollama's context window: system prompt, image tokens and the reply must fit.</param>
/// <param name="Temperature">Null leaves the model's own default.</param>
/// <param name="MaxTokens">OpenRouter's reply cap.</param>
/// <param name="JsonReply">Ask for a JSON object (Ollama's <c>format: "json"</c>). OpenRouter is not
/// asked, because not every routed provider takes <c>response_format</c>.</param>
internal sealed record VisionChatOptions(int NumCtx, double? Temperature, int MaxTokens, bool JsonReply = false);

/// <summary>
/// The HTTP side of every call that shows a model an image: Ollama's <c>/api/chat</c> with an
/// <c>images</c> array, or OpenRouter's chat completions with <c>image_url</c> parts. The callers
/// differ in the prompt and the numbers, never in how a request is put on the wire.
/// </summary>
internal static class VisionChat
{
    public const string OpenRouterHttpClientName = "openrouter";

    private static readonly JsonSerializerOptions BodyJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static Task<string> SendAsync(
        IHttpClientFactory httpClientFactory, ILogger logger, VisionChatRequest request, CancellationToken ct) =>
        request.Provider switch
        {
            ModelProvider.Local => SendOllamaAsync(httpClientFactory, logger, request, ct),
            ModelProvider.OpenRouter => SendOpenRouterAsync(httpClientFactory, logger, request, ct),
            _ => throw new InvalidOperationException($"Unsupported vision provider: {request.Provider}")
        };

    private static async Task<string> SendOllamaAsync(
        IHttpClientFactory httpClientFactory, ILogger logger, VisionChatRequest request, CancellationToken ct)
    {
        var body = new
        {
            model = request.ModelId,
            messages = new object[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user", content = request.UserText, images = request.Base64Images }
            },
            stream = false,
            think = false,
            format = request.Options.JsonReply ? "json" : null,
            options = new { num_ctx = request.Options.NumCtx, temperature = request.Options.Temperature }
        };

        var endpoint = $"{request.BaseUrlOrApiKey.TrimEnd('/')}/api/chat";
        using var client = httpClientFactory.CreateClient(Ollama.OllamaChatTransport.HttpClientName);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        message.Content = new StringContent(JsonSerializer.Serialize(body, BodyJson), Encoding.UTF8, "application/json");
        message.Options.Set(RemoteHttpLoggingHandler.PurposeKey, "local " + request.Purpose);
        message.Options.Set(RemoteHttpLoggingHandler.ModelKey, request.ModelId);

        using var response = await client.SendAsync(message, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Ollama vision HTTP {StatusCode} Url={Url} Body={Body}",
                (int)response.StatusCode, endpoint, Truncate(responseBody, 1000));
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} - {ExtractErrorMessage(responseBody) ?? Truncate(responseBody, 200)}",
                inner: null,
                statusCode: response.StatusCode);
        }

        using var doc = JsonDocument.Parse(responseBody);
        LogOllamaCounters(logger, request, doc.RootElement);
        if (doc.RootElement.TryGetProperty("message", out var reply)
            && reply.TryGetProperty("content", out var content))
        {
            return content.GetString() ?? string.Empty;
        }

        throw new InvalidOperationException("Ollama response carried no message content.");
    }

    /// <summary>
    /// Where a slow local call spent its time, in Ollama's own numbers: loading the model, reading the
    /// prompt (system prompt plus image tokens), writing the reply, and whether it reasoned first
    /// although it was asked not to. Durations arrive in nanoseconds.
    /// </summary>
    private static void LogOllamaCounters(ILogger logger, VisionChatRequest request, JsonElement root)
    {
        static long Number(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.TryGetInt64(out var n) ? n : 0;
        static double Seconds(long nanoseconds) => Math.Round(nanoseconds / 1e9, 1);

        var thinkingChars = root.TryGetProperty("message", out var message)
            && message.TryGetProperty("thinking", out var thinking)
            && thinking.ValueKind == JsonValueKind.String
                ? thinking.GetString()!.Length
                : 0;
        var evalCount = Number(root, "eval_count");
        var evalSeconds = Number(root, "eval_duration") / 1e9;

        logger.LogInformation(
            "Ollama vision done Purpose={Purpose} Model={Model} NumCtx={NumCtx} PromptTokens={PromptTokens} "
            + "ReplyTokens={ReplyTokens} ThinkingChars={ThinkingChars} LoadS={LoadS} PromptS={PromptS} "
            + "ReplyS={ReplyS} TokensPerS={TokensPerS} TotalS={TotalS}",
            request.Purpose, request.ModelId, request.Options.NumCtx,
            Number(root, "prompt_eval_count"), evalCount, thinkingChars,
            Seconds(Number(root, "load_duration")), Seconds(Number(root, "prompt_eval_duration")),
            Seconds(Number(root, "eval_duration")),
            evalSeconds > 0 ? Math.Round(evalCount / evalSeconds, 1) : 0,
            Seconds(Number(root, "total_duration")));
    }

    private static async Task<string> SendOpenRouterAsync(
        IHttpClientFactory httpClientFactory, ILogger logger, VisionChatRequest request, CancellationToken ct)
    {
        var parts = new List<object> { new { type = "text", text = request.UserText } };
        foreach (var image in request.Base64Images)
        {
            // The callers prepare images for either provider; metadata goes only when one leaves
            // for the cloud.
            var prepared = await ImagePayloadNormalizer.PrepareBase64Async(image, ImagePayloadLimits.CloudVision, ct);
            if (prepared.Bytes is null) throw new InvalidOperationException(prepared.Error);
            parts.Add(new
            {
                type = "image_url",
                image_url = new { url = ImageDataUriEncoder.BuildDataUri(Convert.ToBase64String(prepared.Bytes)) }
            });
        }

        var body = new
        {
            model = request.ModelId,
            messages = new object[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user", content = parts }
            },
            stream = false,
            temperature = request.Options.Temperature,
            max_tokens = request.Options.MaxTokens
        };

        using var client = httpClientFactory.CreateClient(OpenRouterHttpClientName);
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, BodyJson), Encoding.UTF8, "application/json")
        };
        message.Headers.TryAddWithoutValidation("Authorization", $"Bearer {request.BaseUrlOrApiKey}");
        message.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/mr444/ImageGenerator.MAUI");
        message.Headers.TryAddWithoutValidation("X-Title", "Emberforge");
        message.Options.Set(RemoteHttpLoggingHandler.PurposeKey, "remote " + request.Purpose);
        message.Options.Set(RemoteHttpLoggingHandler.ModelKey, request.ModelId);

        using var response = await client.SendAsync(message, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "OpenRouter vision HTTP {StatusCode} Body={Body}",
                (int)response.StatusCode, Truncate(responseBody, 1000));
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} - {ExtractErrorMessage(responseBody) ?? Truncate(responseBody, 200)}",
                inner: null,
                statusCode: response.StatusCode);
        }

        using var doc = JsonDocument.Parse(responseBody);
        if (doc.RootElement.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0
            && choices[0].TryGetProperty("message", out var reply)
            && reply.TryGetProperty("content", out var content))
        {
            return ExtractOpenRouterContent(content);
        }

        throw new InvalidOperationException("OpenRouter response carried no message content.");
    }

    private static string ExtractOpenRouterContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? string.Empty;

        if (content.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.TryGetProperty("type", out var type)
                && type.GetString() == "text"
                && part.TryGetProperty("text", out var text))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(text.GetString());
            }
        }

        return sb.ToString();
    }

    public static string StripDataUriPrefix(string value)
    {
        var comma = value.IndexOf(',');
        return value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
            ? value[(comma + 1)..]
            : value;
    }

    public static string? ExtractErrorMessage(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind != JsonValueKind.Object)
                    return error.GetString();

                var messageText = error.TryGetProperty("message", out var message)
                    ? message.GetString()
                    : null;
                var rawText = error.TryGetProperty("metadata", out var metadata)
                    && metadata.ValueKind == JsonValueKind.Object
                    && metadata.TryGetProperty("raw", out var raw)
                    ? raw.GetString()
                    : null;

                return string.IsNullOrWhiteSpace(rawText)
                    ? messageText
                    : string.IsNullOrWhiteSpace(messageText)
                        ? rawText
                        : $"{messageText}: {rawText}";
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max] + "...";
}

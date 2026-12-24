using System.Net;
using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External.Anthropic;
using ImageGenerator.MAUI.Infrastructure.External.Ollama;
using ImageGenerator.MAUI.Infrastructure.External.OpenRouter;
using ImageGenerator.MAUI.Infrastructure.External.Vision;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

/// <summary>
/// A bad key, a rate limit and a missing model, for every LLM call the app makes. The services show the
/// exception's message to the user, so it has to carry the status and the provider's own words.
/// Bodies follow each provider's documented error shape.
/// </summary>
public sealed class LlmHttpErrorTests
{
    public enum Call { AnthropicChat, OllamaChat, OpenRouterChat, OllamaVision, OpenRouterVision }

    private const string ApiKey = "sk-secret-key";

    private const string OpenRouterRateLimit =
        """{"error":{"message":"Provider returned error","code":429,"metadata":{"raw":"some/model is temporarily rate-limited upstream","provider_name":"X"}}}""";

    // Ollama checks no key itself; a 401 comes from a reverse proxy in front of it, as HTML.
    private const string ProxyUnauthorized = "<html><body><h1>401 Authorization Required</h1></body></html>";

    [Theory]
    [InlineData(Call.AnthropicChat, 401, """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""", "invalid x-api-key")]
    [InlineData(Call.AnthropicChat, 429, """{"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed your rate limit"}}""", "exceed your rate limit")]
    [InlineData(Call.AnthropicChat, 404, """{"type":"error","error":{"type":"not_found_error","message":"model: claude-gone"}}""", "model: claude-gone")]
    [InlineData(Call.OllamaChat, 401, ProxyUnauthorized, "401 Authorization Required")]
    [InlineData(Call.OllamaChat, 429, """{"error":"too many concurrent requests"}""", "too many concurrent requests")]
    [InlineData(Call.OllamaChat, 404, """{"error":"model 'gone:7b' not found"}""", "model 'gone:7b' not found")]
    [InlineData(Call.OpenRouterChat, 401, """{"error":{"message":"User not found.","code":401}}""", "User not found.")]
    [InlineData(Call.OpenRouterChat, 429, OpenRouterRateLimit, "Provider returned error")]
    [InlineData(Call.OpenRouterChat, 404, """{"error":{"message":"No endpoints found for some/gone.","code":404}}""", "No endpoints found for some/gone.")]
    [InlineData(Call.OllamaVision, 401, ProxyUnauthorized, "401 Authorization Required")]
    [InlineData(Call.OllamaVision, 429, """{"error":"too many concurrent requests"}""", "too many concurrent requests")]
    [InlineData(Call.OllamaVision, 404, """{"error":"model 'gone:7b' not found"}""", "model 'gone:7b' not found")]
    [InlineData(Call.OpenRouterVision, 401, """{"error":{"message":"User not found.","code":401}}""", "User not found.")]
    [InlineData(Call.OpenRouterVision, 429, OpenRouterRateLimit, "Provider returned error: some/model is temporarily rate-limited upstream")]
    [InlineData(Call.OpenRouterVision, 404, """{"error":{"message":"No endpoints found for some/gone.","code":404}}""", "No endpoints found for some/gone.")]
    public async Task ErrorReply_ThrowsWithTheStatusAndTheProvidersReason(Call call, int status, string body, string reason)
    {
        var act = () => SendAsync(call, (HttpStatusCode)status, body);

        var thrown = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        thrown.StatusCode.Should().Be((HttpStatusCode)status);
        thrown.Message.Should().StartWith($"HTTP {status}").And.Contain(reason);
        thrown.Message.Should().NotContain(ApiKey);
    }

    private static Task<string> SendAsync(Call call, HttpStatusCode status, string body)
    {
        var http = new StubHttpClientFactory(new HttpClient(new CannedHandler(status, body)));
        var log = NullLogger.Instance;
        ChatTurn[] turns = [new("user", "hi")];
        var ct = CancellationToken.None;
        return call switch
        {
            Call.AnthropicChat => AnthropicMessagesTransport.SendAsync(http, log, "claude-gone", ApiKey, "system", turns, null, ct),
            Call.OllamaChat => OllamaChatTransport.SendAsync(http, log, "http://host:11434", "gone:7b", "system", turns, null, ct),
            Call.OpenRouterChat => OpenRouterChatTransport.SendAsync(http, log, ApiKey, "some/gone", "system", turns, null, ct),
            Call.OllamaVision => VisionChat.SendAsync(http, log, Vision(ModelProvider.Local, "http://host:11434"), ct),
            Call.OpenRouterVision => VisionChat.SendAsync(http, log, Vision(ModelProvider.OpenRouter, ApiKey), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(call))
        };
    }

    private static VisionChatRequest Vision(ModelProvider provider, string baseUrlOrKey) => new(
        provider, "some/gone", baseUrlOrKey, "system", "look",
        [Convert.ToBase64String(TestImages.Encode((image, ms) => image.SaveAsPng(ms)))],
        new VisionChatOptions(8192, null, 100), "test");
}

using System.Text;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.External.Vision;

/// <summary>
/// Ideogram's "magic prompt" step for edits, run on a vision model the user already has: the
/// bundled system prompt is Ideogram's own (<c>edit-instruction-caption.md</c>, Apache-2.0), and the
/// user message is laid out exactly as their pipeline lays it out, because the prompt refers to
/// that layout: every image first, then
/// <code>
/// REFERENCE IMAGE ASPECT RATIOS:
///   image 1: 3:2
///
/// USER PROMPT:
/// remove the bicycle
/// </code>
/// The ratios come from the images as queued, since the model only sees 1024 px copies and would
/// otherwise estimate the proportions. The reply goes through <see cref="InstructionCaption"/>:
/// <c>target_canvas</c> is dropped, the keys are put in order and the schema is checked.
/// </summary>
public sealed class EditCaptionService : IEditCaptionService
{
    private const string SystemPromptAsset = "PromptBuilder/edit-instruction-caption.md";
    private const string OverrideFileName = "edit-instruction-caption.md";

    // The system prompt alone is ~6.5k tokens; a 1024 px image is up to ~1.5k more on the common
    // local vision models, and the caption about 1k. 8k (the observer's window) would cut it off.
    internal static readonly VisionChatOptions Options =
        new(NumCtx: 16384, Temperature: null, MaxTokens: 4096, JsonReply: true);

    private readonly IOpenRouterTokenStore? _openRouterTokenStore;
    private readonly ILogger<EditCaptionService> _logger;
    private readonly Func<VisionChatRequest, CancellationToken, Task<string>> _send;
    private readonly Func<string, Task<Stream>> _assetOpener;
    private readonly string _promptDirectory;

    public EditCaptionService(
        ILogger<EditCaptionService> logger,
        IHttpClientFactory httpClientFactory,
        IOpenRouterTokenStore? openRouterTokenStore = null)
        : this(
            logger,
            (request, ct) => VisionChat.SendAsync(
                httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)), logger, request, ct),
            openRouterTokenStore)
    {
    }

    internal EditCaptionService(
        ILogger<EditCaptionService> logger,
        Func<VisionChatRequest, CancellationToken, Task<string>> send,
        IOpenRouterTokenStore? openRouterTokenStore = null,
        string? promptDirectoryOverride = null,
        Func<string, Task<Stream>>? assetOpener = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _openRouterTokenStore = openRouterTokenStore;
        _assetOpener = assetOpener ?? FileSystem.OpenAppPackageFileAsync;
        _promptDirectory = string.IsNullOrWhiteSpace(promptDirectoryOverride)
            ? OutputPaths.PromptBuilderDirectory
            : promptDirectoryOverride;
    }

    public async Task<EditCaptionResult> ExpandAsync(EditCaptionRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.EditRequest))
            return EditCaptionResult.Fail("Type what should change in the prompt box first, e.g. \"remove the bicycle\".");
        if (request.Base64Images.Count == 0)
            return EditCaptionResult.Fail("Add the image to edit in the Input Image card first.");

        var target = request.Target;
        if (target.Provider is not (ModelProvider.Local or ModelProvider.OpenRouter))
        {
            _logger.LogWarning("EditCaption: asked to use {Provider}, which cannot take an image in this build", target.Provider);
            return EditCaptionResult.Fail(
                $"{target.ProviderLabel} cannot look at images in this build — pick Ollama or OpenRouter.");
        }
        if (!target.HasModel)
            return EditCaptionResult.Fail(target.MissingModelError("in the edit helper row"));

        var images = new List<string>(request.Base64Images.Count);
        var ratios = new StringBuilder();
        for (var i = 0; i < request.Base64Images.Count; i++)
        {
            var prepared = await PrepareImageAsync(request.Base64Images[i], ct);
            if (prepared.Error is not null)
                return EditCaptionResult.Fail($"Input image {i + 1}: {prepared.Error}");
            images.Add(prepared.Base64!);
            ratios.Append($"  image {i + 1}: {prepared.AspectRatio}\n");
        }

        string systemPrompt;
        try
        {
            systemPrompt = await LoadPromptAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EditCaption: failed to load the system prompt");
            return EditCaptionResult.Fail("Couldn't load the edit-caption instructions. See app.log.");
        }

        var (credential, credentialError) = await ResolveCredentialAsync(target);
        if (credentialError is not null)
            return EditCaptionResult.Fail(credentialError);

        var userText = $"REFERENCE IMAGE ASPECT RATIOS:\n{ratios}\nUSER PROMPT:\n{request.EditRequest.Trim()}";

        string reply;
        try
        {
            reply = await _send(
                new VisionChatRequest(
                    target.Provider, target.ModelId, credential, systemPrompt, userText, images, Options,
                    "edit caption"),
                ct);
        }
        catch (Polly.Timeout.TimeoutRejectedException ex)
        {
            // Seen with qwen3-vl:32b: a model that always reasons first spends thousands of tokens on
            // these long instructions before the caption starts, whatever "think: false" says.
            _logger.LogError(ex, "EditCaption: model call timed out Provider={Provider} Model={Model}", target.Provider, target.ModelId);
            return EditCaptionResult.Fail(
                $"{target.ModelId} took too long. A model that always thinks first, or one too large for the GPU, "
                + "does not finish these long instructions in time — pick one without thinking, e.g. gemma3:27b.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EditCaption: model call failed Provider={Provider} Model={Model}", target.Provider, target.ModelId);
            return EditCaptionResult.Fail($"The edit helper couldn't reach {target.ProviderLabel}: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(reply))
            return EditCaptionResult.Fail($"{target.ModelId} returned nothing. Try again or pick another vision model.");

        var caption = InstructionCaption.FromModelReply(reply);
        if (caption.Json is null)
        {
            _logger.LogWarning(
                "EditCaption: unusable reply Model={Model} Problem={Problem} Reply={Reply}",
                target.ModelId, caption.Error, reply.Length > 2000 ? reply[..2000] + "..." : reply);
            return EditCaptionResult.Fail(
                $"{target.ModelId} did not return a usable caption ({caption.Error}). Try again or pick a stronger vision model.");
        }

        _logger.LogInformation("EditCaption: caption ready Model={Model} Chars={Chars}", target.ModelId, caption.Json.Length);
        return EditCaptionResult.Ok(caption.Json);
    }

    private sealed record PreparedImage(string? Base64, string? AspectRatio, string? Error);

    /// <summary>The 1024 px copy the model looks at, and the ratio of the image as queued.</summary>
    private static async Task<PreparedImage> PrepareImageAsync(string base64, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(VisionChat.StripDataUriPrefix(base64));
        }
        catch (FormatException)
        {
            return new PreparedImage(null, null, "not valid base64 — re-add it.");
        }

        SixLabors.ImageSharp.ImageInfo info;
        try
        {
            info = SixLabors.ImageSharp.Image.Identify(bytes);
        }
        catch (Exception ex) when (ex is SixLabors.ImageSharp.UnknownImageFormatException
                                       or SixLabors.ImageSharp.InvalidImageContentException)
        {
            return new PreparedImage(null, null, "not an image this app can read.");
        }

        var prepared = await ImagePayloadNormalizer.PrepareAsync(bytes, ImagePayloadLimits.Vision, ct);
        return prepared.Bytes is null
            ? new PreparedImage(null, null, prepared.Error)
            : new PreparedImage(Convert.ToBase64String(prepared.Bytes), AspectRatio(info.Width, info.Height), null);
    }

    /// <summary>"2512×1680" → "157:105": reduced, never rounded to a common ratio, as Ideogram's pipeline does.</summary>
    internal static string AspectRatio(int width, int height)
    {
        var divisor = Gcd(width, height);
        if (divisor == 0) divisor = 1;
        return $"{width / divisor}:{height / divisor}";
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return Math.Abs(a);
    }

    private async Task<(string Credential, string? Error)> ResolveCredentialAsync(LlmTarget target)
    {
        if (target.Provider != ModelProvider.OpenRouter)
            return (ModelConstants.Ollama.ResolveBaseUrl(target.BaseUrl), null);

        if (_openRouterTokenStore is null)
            return (string.Empty, "OpenRouter support is not registered in this build.");

        var apiKey = await _openRouterTokenStore.LoadAsync();
        return string.IsNullOrWhiteSpace(apiKey)
            ? (string.Empty, LlmCredentials.MissingKeyMessage("OpenRouter"))
            : (apiKey, null);
    }

    /// <summary>A file of the same name in the prompt-builder folder replaces the bundled prompt.</summary>
    private async Task<string> LoadPromptAsync()
    {
        var overridePath = Path.Combine(_promptDirectory, OverrideFileName);
        if (File.Exists(overridePath))
            return await File.ReadAllTextAsync(overridePath);

        await using var stream = await _assetOpener(SystemPromptAsset);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}

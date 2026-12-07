using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.External.Vision;

/// <summary>
/// Factual image-observation pass used by "Describe an idea" when the idea source is a reference image.
/// Routes to local Ollama and OpenRouter vision models from the <see cref="LlmTarget"/> the caller
/// resolved: which model and which address are answers supplied by the picker, not questions asked of
/// the settings store. Claude is not wired for images, so the target's provider is checked, not assumed.
/// </summary>
public sealed class VisionObservationService : IVisionObservationService
{
    public const string OpenRouterHttpClientName = VisionChat.OpenRouterHttpClientName;

    private const string ObservationSystemPromptAsset = "PromptBuilder/image-observation.md";
    private const string ObservationOverrideFileName = "image-observation.md";
    private const int NumCtx = 8192;
    private const double Temperature = 0.2;
    private const int MaxTokens = 1200;

    private readonly IOpenRouterTokenStore? _openRouterTokenStore;
    private readonly ILogger<VisionObservationService> _logger;
    private readonly Func<string, Task<Stream>> _assetOpener;
    private readonly string _promptDirectory;
    private readonly ObservationCompletion _complete;

    /// <param name="baseUrlOrApiKey">
    /// What a completed call needs that is not in the target: the Ollama address for a local call, the
    /// OpenRouter key for a remote one. Named for both jobs because it is one parameter serving two — a
    /// wart kept deliberately, since splitting it would touch every test seam to no user-visible gain.
    /// </param>
    internal delegate Task<string> ObservationCompletion(
        ModelProvider provider,
        string modelId,
        string baseUrlOrApiKey,
        string systemPrompt,
        string base64Image,
        CancellationToken ct);

    public VisionObservationService(
        ILogger<VisionObservationService> logger,
        IHttpClientFactory httpClientFactory,
        IOpenRouterTokenStore? openRouterTokenStore = null)
        : this(
            logger,
            httpClientFactory,
            BuildHttpCompletion(httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory)), logger),
            openRouterTokenStore)
    {
    }

    internal VisionObservationService(
        ILogger<VisionObservationService> logger,
        IHttpClientFactory httpClientFactory,
        ObservationCompletion completion,
        IOpenRouterTokenStore? openRouterTokenStore = null,
        string? promptDirectoryOverride = null,
        Func<string, Task<Stream>>? assetOpener = null)
    {
        _openRouterTokenStore = openRouterTokenStore;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _complete = completion ?? throw new ArgumentNullException(nameof(completion));
        _assetOpener = assetOpener ?? FileSystem.OpenAppPackageFileAsync;
        _promptDirectory = string.IsNullOrWhiteSpace(promptDirectoryOverride)
            ? OutputPaths.PromptBuilderDirectory
            : promptDirectoryOverride;
    }

    public async Task<VisionObservationResult> ObserveAsync(
        VisionObservationRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Base64Image))
            return VisionObservationResult.Fail("Pick a reference image first.");

        var target = request.Target;
        if (target.Provider is not (ModelProvider.Local or ModelProvider.OpenRouter))
        {
            // Named in the log as well as on screen: "not available in this build" is only worth reading
            // if the log can tell a missing capability apart from a broken network.
            _logger.LogWarning(
                "VisionObservation: asked to observe with {Provider}, which cannot take an image in this build",
                target.Provider);
            return VisionObservationResult.Fail(
                $"{target.ProviderLabel} cannot observe images in this build — pick Ollama or OpenRouter.");
        }

        if (!target.HasModel)
            return VisionObservationResult.Fail(target.MissingModelError("in the vision model row above"));

        string systemPrompt;
        try
        {
            systemPrompt = await LoadPromptAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VisionObservation: failed to load the observation prompt");
            return VisionObservationResult.Fail("Couldn't load the image-observation instructions. See app.log.");
        }

        var (baseUrlOrApiKey, credentialError) = await ResolveCredentialAsync(target);
        if (credentialError is not null)
            return VisionObservationResult.Fail(credentialError);

        string raw;
        try
        {
            raw = await _complete(
                target.Provider,
                target.ModelId,
                baseUrlOrApiKey,
                systemPrompt,
                VisionChat.StripDataUriPrefix(request.Base64Image),
                ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VisionObservation: model call failed Provider={Provider}", target.Provider);
            return VisionObservationResult.Fail(
                $"The image observer couldn't reach {target.ProviderLabel}: {ex.Message}");
        }

        var observation = raw.Trim();
        return string.IsNullOrEmpty(observation)
            ? VisionObservationResult.Fail($"{target.ProviderLabel} returned an empty image observation. Try another vision model.")
            : VisionObservationResult.Ok(observation);
    }

    /// <summary>
    /// The one thing the caller cannot supply: the secret. Model and address come from the caller's
    /// target, so the model on screen is the model called.
    /// </summary>
    private async Task<(string BaseUrlOrApiKey, string? Error)> ResolveCredentialAsync(LlmTarget target)
    {
        if (target.Provider == ModelProvider.OpenRouter)
        {
            if (_openRouterTokenStore is null)
            {
                _logger.LogWarning(
                    "VisionObservation: OpenRouter was asked to observe with no {Store} registered.",
                    nameof(IOpenRouterTokenStore));
                return (string.Empty, "OpenRouter support is not registered in this build.");
            }

            var apiKey = await _openRouterTokenStore.LoadAsync();
            return string.IsNullOrWhiteSpace(apiKey)
                ? (string.Empty, LlmCredentials.MissingKeyMessage("OpenRouter"))
                : (apiKey, null);
        }

        // Local needs no secret, only an address; the target already carries the configured one.
        return (ModelConstants.Ollama.ResolveBaseUrl(target.BaseUrl), null);
    }

    private async Task<string> LoadPromptAsync()
    {
        EnsureOverrideReadme();

        var overridePath = Path.Combine(_promptDirectory, ObservationOverrideFileName);
        if (File.Exists(overridePath))
            return await File.ReadAllTextAsync(overridePath);

        await using var stream = await _assetOpener(ObservationSystemPromptAsset);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private void EnsureOverrideReadme()
    {
        try
        {
            Directory.CreateDirectory(_promptDirectory);

            var readmePath = Path.Combine(_promptDirectory, "README.txt");
            if (!File.Exists(readmePath))
            {
                File.WriteAllText(readmePath,
                    """
                    "Describe an idea" prompt builder — private overrides
                    ======================================================

                    Drop image-observation.md here to replace the bundled reference-image observation
                    instructions. Drop vpe-prompt.md or system-prompt.md for the existing prose and
                    Ideogram JSON passes, or edit-instruction-caption.md for the generator's Edit helper.
                    """);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VisionObservation: could not seed the override folder README Dir={Dir}", _promptDirectory);
        }
    }

    private static ObservationCompletion BuildHttpCompletion(IHttpClientFactory httpClientFactory, ILogger logger) =>
        (provider, modelId, baseUrlOrApiKey, systemPrompt, base64Image, ct) => VisionChat.SendAsync(
            httpClientFactory,
            logger,
            new VisionChatRequest(
                provider, modelId, baseUrlOrApiKey, systemPrompt,
                "Observe the attached reference image.", [base64Image],
                new VisionChatOptions(NumCtx, Temperature, MaxTokens), "image observation"),
            ct);
}

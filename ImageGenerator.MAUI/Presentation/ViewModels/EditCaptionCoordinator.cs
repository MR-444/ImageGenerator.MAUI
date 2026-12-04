using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// The edit helper in the generator's Input Image card: turns the short request in the prompt box
/// ("remove the bicycle") into an instruction caption, in place, by showing a vision model the
/// input image(s). The caption replaces the request so it can be read and corrected before Generate;
/// every Generate after that reuses it, seeds included.
///
/// Expanding again while the prompt box still holds the caption it wrote starts from the original
/// request, so a second press is a second take rather than a caption of a caption. The request is
/// kept until then, and <see cref="RestoreRequestCommand"/> puts it back.
/// </summary>
public sealed partial class EditCaptionCoordinator : ObservableObject
{
    private readonly IEditCaptionService _service;
    private readonly GeneratorSettingsReader _settings;
    private readonly ILogger<EditCaptionCoordinator> _logger;
    private readonly IGpuGate? _gpuGate;
    private readonly IOllamaModelCatalog? _ollamaCatalog;

    private Func<ImageGenerationParameters>? _parameters;
    private CancellationTokenSource? _cts;

    /// <summary>The request the last caption was written from, and that caption.</summary>
    private string? _lastRequest;
    private string? _lastCaption;

    public EditCaptionCoordinator(
        IEditCaptionService service,
        AppSettingsCoordinator settings,
        IUiStateStore uiStateStore,
        ILogger<EditCaptionCoordinator> logger,
        IGpuGate? gpuGate = null,
        IOllamaModelCatalog? ollamaCatalog = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(uiStateStore);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = new GeneratorSettingsReader(settings);
        _gpuGate = gpuGate;
        _ollamaCatalog = ollamaCatalog;

        Model = new ModelChoiceState(
            ModelRole.EditCaption, uiStateStore, settings.VisionModelSources, ModelProvider.Local,
            HelperFor,
            baseUrlFor: p => p == ModelProvider.Local ? _settings.OllamaBaseUrl : string.Empty);
    }

    /// <summary>Raised for every user-visible outcome; the generator shows it in its status line.</summary>
    public event Action<string, StatusKind>? StatusRaised;

    /// <summary>Which vision model writes the caption, remembered for this role alone.</summary>
    public ModelChoiceState Model { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExpandCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreRequestCommand))]
    private bool _isBusy;

    /// <summary>The generator hands over its parameters; read per call because the instance is replaceable.</summary>
    public void Attach(Func<ImageGenerationParameters> parameters) => _parameters = parameters;

    private static string HelperFor(ModelProvider provider) => provider switch
    {
        ModelProvider.OpenRouter =>
            "Billed to the OpenRouter key in Settings; the input image is sent to the selected provider. One call per press.",
        _ => "Free — runs on the Ollama server configured in Settings. Pick a vision model without thinking that fits the GPU (e.g. gemma3:27b): one that always thinks first runs for minutes."
    };

    [RelayCommand(CanExecute = nameof(CanExpand))]
    private async Task ExpandAsync()
    {
        if (_parameters?.Invoke() is not { } parameters)
            return;

        var prompt = parameters.Prompt ?? string.Empty;
        string request;
        if (_lastRequest is not null && prompt == _lastCaption)
        {
            request = _lastRequest;
        }
        else if (InstructionCaption.LooksLikeInstructionCaption(prompt))
        {
            SetStatus(
                "The prompt box already holds an edit caption. Type a short request instead, e.g. \"remove the bicycle\".",
                StatusKind.Warning);
            return;
        }
        else
        {
            request = prompt.Trim();
        }

        // Resolved once: the picker may move while the call runs, and the call must not change who it bills.
        var target = Model.Target;
        var images = parameters.ImagePrompts.ToList();
        var usesSharedGpu = target.Provider == ModelProvider.Local && _gpuGate is not null && _settings.SharesGpuWithComfyUi;

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        IDisposable? gpuLease = null;
        try
        {
            if (usesSharedGpu)
            {
                SetStatus("Waiting for the current render to finish…", StatusKind.Info);
                gpuLease = await _gpuGate!.AcquireAsync(cts.Token);
            }

            SetStatus($"Asking {target.ModelId} on {target.ProviderLabel} to write the edit caption…", StatusKind.Info);
            var result = await _service.ExpandAsync(new EditCaptionRequest(target, images, request), cts.Token);
            if (result.Caption is null)
            {
                SetStatus(result.Error ?? "Couldn't write the edit caption.", StatusKind.Error);
                return;
            }

            _lastRequest = request;
            _lastCaption = result.Caption;
            parameters.Prompt = result.Caption;
            RestoreRequestCommand.NotifyCanExecuteChanged();
            SetStatus("Edit caption ready — check it, then Generate. Expand again for another take.", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Edit caption cancelled.", StatusKind.Info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EditCaption.Expand failed");
            SetStatus($"Couldn't write the edit caption: {ex.Message}", StatusKind.Error);
        }
        finally
        {
            try
            {
                // CancellationToken.None: a cancelled call must still free the VRAM a render needs.
                if (target.Provider == ModelProvider.Local && _ollamaCatalog is not null)
                    await _ollamaCatalog.UnloadAsync(target.BaseUrl, target.ModelId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "EditCaption: Ollama model unload failed");
            }
            finally
            {
                gpuLease?.Dispose();
                _cts = null;
                IsBusy = false;
            }
        }
    }

    private bool CanExpand() => !IsBusy;

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _cts?.Cancel();

    /// <summary>Puts the request the current caption was written from back into the prompt box.</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreRequest))]
    private void RestoreRequest()
    {
        if (_parameters?.Invoke() is not { } parameters || _lastRequest is null)
            return;
        parameters.Prompt = _lastRequest;
        SetStatus("Edit request restored.", StatusKind.Info);
    }

    private bool CanRestoreRequest() => !IsBusy && _lastRequest is not null;

    private void SetStatus(string message, StatusKind kind) => StatusRaised?.Invoke(message, kind);
}

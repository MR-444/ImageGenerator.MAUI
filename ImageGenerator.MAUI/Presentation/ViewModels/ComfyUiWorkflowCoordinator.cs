using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Core.Application.Interfaces;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Descriptors.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.ValueObjects;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Shared.Constants;
using Microsoft.Extensions.Logging;
using static ImageGenerator.MAUI.Presentation.Common.UiDispatcher;
using ImageGenerationParameters = ImageGenerator.MAUI.Core.Domain.Entities.ImageGenerationParameters;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// Sub-VM that owns every ComfyUI workflow probe: the read-only baked-model display, the
/// quality-preset picker, the Krea-2 LoRA catalog, the LoadImage input-image capability and
/// the "Upscale after render" chain plus its upscale-factor picker. Created and held by
/// GeneratorViewModel (exposed as <c>ComfyUi</c>); bound from the ComfyUI cards on MainPage.
///
/// Concurrency contract — why this code looks over-defensive: each probe is fired
/// fire-and-forget from RefreshCapabilities with its OWN monotonic version token, so a slow
/// /models/loras round-trip can never discard a fast local workflow-file update. Every
/// completion re-checks its token both before and inside the DispatchToUi hop. Do not merge
/// the tokens and do not await the probes sequentially.
///
/// The three Pickers bind <see cref="PickerChoice"/>s, so a WinUI Picker's own pushes during
/// and after an ItemsSource swap never count as picks. A pick applies and persists; a restore
/// shows its value with <c>Show</c> and applies it explicitly, and is never persisted.
/// </summary>
public sealed partial class ComfyUiWorkflowCoordinator : ObservableObject
{
    private readonly IComfyUiCheckpointService _checkpointService;

    // Optional: absent in the unit-test harness and on hosts without a ComfyUI install, in
    // which case the LoRA picker stays hidden rather than probing a server that isn't there.
    private readonly IComfyUiLoraService? _comfyUiLoraService;
    private readonly IUiStateStore _uiStateStore;
    private readonly ILogger _logger;

    // Delegate collaborators, same shape as BatchCoordinator / InputImagesCoordinator: the
    // workflow state lives here, but the parameters it patches, the capabilities it raises and
    // the attached-image collection it truncates all belong to GeneratorViewModel.
    private readonly Func<ImageGenerationParameters> _parametersAccessor;
    private readonly Func<ModelCapabilities> _capsAccessor;
    private readonly Action<ModelCapabilities> _capsSetter;
    private readonly Action<int> _truncateInputImages;
    // Options, then the workflow's own value when the size is tied to the input image.
    private readonly Action<IReadOnlyList<string>?, string?> _applyResolutionOptions;

    public ComfyUiWorkflowCoordinator(
        IComfyUiCheckpointService checkpointService,
        IUiStateStore uiStateStore,
        ILogger logger,
        Func<ImageGenerationParameters> parametersAccessor,
        Func<ModelCapabilities> capsAccessor,
        Action<ModelCapabilities> capsSetter,
        Action<int> truncateInputImages,
        Action<IReadOnlyList<string>?, string?> applyResolutionOptions,
        IComfyUiLoraService? comfyUiLoraService = null)
    {
        _checkpointService = checkpointService ?? throw new ArgumentNullException(nameof(checkpointService));
        _uiStateStore = uiStateStore ?? throw new ArgumentNullException(nameof(uiStateStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _parametersAccessor = parametersAccessor ?? throw new ArgumentNullException(nameof(parametersAccessor));
        _capsAccessor = capsAccessor ?? throw new ArgumentNullException(nameof(capsAccessor));
        _capsSetter = capsSetter ?? throw new ArgumentNullException(nameof(capsSetter));
        _truncateInputImages = truncateInputImages ?? throw new ArgumentNullException(nameof(truncateInputImages));
        _applyResolutionOptions = applyResolutionOptions ?? throw new ArgumentNullException(nameof(applyResolutionOptions));
        _comfyUiLoraService = comfyUiLoraService;

        QualityPresetChoice = new PickerChoice(OnQualityPresetPicked);
        Krea2LoraChoice = new PickerChoice(OnKrea2LoraPicked);
        Krea2LoraChoice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PickerChoice.Selected)) OnPropertyChanged(nameof(IsKrea2LoraSelected));
        };
        UpscaleFactorChoice = new PickerChoice(OnUpscaleFactorPicked);
    }

    /// <summary>
    /// The live parameters instance, re-read on every access. Named <c>Parameters</c> so the
    /// probe bodies that moved here read exactly as they did on GeneratorViewModel; never
    /// capture it once, since Parameters can be swapped (Remix) and a capture would strand the
    /// ComfyUi* writes on the discarded instance.
    /// </summary>
    private ImageGenerationParameters Parameters => _parametersAccessor();

    /// <summary>
    /// Re-hydrate every workflow-derived control for <paramref name="modelValue"/>. Eight
    /// independent discards on purpose — see the version-token contract on the class.
    /// </summary>
    internal void RefreshForModel(string? modelValue)
    {
        MossProbe = RefreshMossSlotAsync(modelValue);
        _ = RefreshBakedModelAsync(modelValue);
        _ = RefreshQualityPresetOptionsAsync(modelValue);
        _ = RefreshKrea2LoraOptionsAsync(modelValue);
        _ = RefreshInputImageSupportAsync(modelValue);
        _ = RefreshResolutionSupportAsync(modelValue);
        _ = RefreshDenoiseSupportAsync(modelValue);
        _ = RefreshUpscaleOptionAsync(modelValue);
    }

    /// <summary>
    /// Awaited by <c>GeneratorViewModel.RefreshModelsAsync</c>: a catalog refresh can change
    /// which ComfyUI workflows exist, and this one has a server round-trip worth surfacing
    /// after the catalog is applied rather than fire-and-forget.
    /// </summary>
    internal Task RefreshLorasForCurrentModelAsync(string? modelValue) =>
        RefreshKrea2LoraOptionsAsync(modelValue);

    /// <summary>
    /// Body of GeneratorViewModel's <c>Parameters.UpscaleAfterRender</c> hook, moved here so
    /// <see cref="_suppressUpscalePersist"/> stays private to this class. Checking the box arms
    /// the upscale factor when the UltimateSDUpscale slot lives in the chain workflow, and the
    /// factor card's visibility follows the same rule.
    /// </summary>
    public void OnUpscaleAfterRenderChanged()
    {
        ApplyUpscaleFactor();
        OnPropertyChanged(nameof(IsUpscaleFactorVisible));
        // Per-workflow persistence; suppressed during the RefreshUpscaleOption
        // restore and the HideUpscaleOption clear (capability consequences, not
        // user picks).
        if (!_suppressUpscalePersist && ModelConstants.ComfyUi.IsId(Parameters.Model))
        {
            _uiStateStore.PersistComfyUiUpscaleAfter(
                Parameters.UpscaleAfterRender,
                ModelConstants.ComfyUi.WorkflowName(Parameters.Model));
        }
    }

    /// <summary>Set while a MOSS-Image workflow is selected; it reads another JSON than Ideogram.</summary>
    [ObservableProperty]
    private ComfyUiMossSlot? _mossSlot;

    /// <summary>Done when <see cref="MossSlot"/> is right for the selected model.</summary>
    internal Task MossProbe { get; private set; } = Task.CompletedTask;

    // Monotonic token, same role as _checkpointRefreshVersion.
    private int _mossRefreshVersion;

    private async Task RefreshMossSlotAsync(string? modelValue)
    {
        var version = ++_mossRefreshVersion;
        DispatchToUi(() => MossSlot = null);
        if (!ModelConstants.ComfyUi.IsId(modelValue)) return;
        try
        {
            var slot = await _checkpointService.GetWorkflowMossSlotAsync(ModelConstants.ComfyUi.WorkflowName(modelValue!));
            // Awaited through the hop, so that MossProbe only completes once the slot is set.
            var applied = new TaskCompletionSource();
            DispatchToUi(() =>
            {
                try
                {
                    if (version == _mossRefreshVersion) MossSlot = slot;
                }
                finally { applied.SetResult(); }
            });
            await applied.Task;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MOSS workflow refresh failed Model={Model}", modelValue);
        }
    }

    // ComfyUI baked-model display. The workflow file IS the model choice (one provider entry
    // per file), so the loader's model is shown read-only — swapping it inside a tuned
    // workflow would break the settings baked around it. Hidden whenever the workflow has no
    // unambiguous literal loader.
    [ObservableProperty]
    private string _bakedModelName = string.Empty;

    [ObservableProperty]
    private bool _supportsCheckpoint;

    // "Checkpoint" (CheckpointLoaderSimple) or "Diffusion model" (UNETLoader) — set per the
    // selected workflow's loader kind.
    [ObservableProperty]
    private string _checkpointLabel = "Checkpoint";

    // Monotonic token: a slower file probe for a previously selected model must not clobber
    // the display of the model selected after it.
    private int _checkpointRefreshVersion;

    // ComfyUI quality-preset picker (the workflow's single CustomCombo node). Options come
    // from the file itself — option1..option4 — with the baked-in choice first (= no patch);
    // no server fetch. Hidden whenever the workflow has no unambiguous CustomCombo.
    public PickerChoice QualityPresetChoice { get; }

    [ObservableProperty]
    private bool _supportsQualityPreset;

    private string? _workflowDefaultPreset;
    // Monotonic token, same role as _checkpointRefreshVersion.
    private int _presetRefreshVersion;

    // Krea-2 LoRA picker. The workflow probe is local; options are fetched from the selected
    // ComfyUI host's native /models/loras catalog. "No LoRA" maps to an empty request sentinel.
    // Keep recognizing the original "None" label when restoring preferences written by v2.1.0.
    internal const string NoKrea2LoraOption = "No LoRA";
    private const string LegacyNoKrea2LoraOption = "None";

    public PickerChoice Krea2LoraChoice { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKrea2LoraSelected))]
    private bool _supportsKrea2Lora;

    [ObservableProperty]
    private bool _isLoadingKrea2Loras;

    [ObservableProperty]
    private string? _krea2LoraStatusText;

    public bool IsKrea2LoraSelected =>
        SupportsKrea2Lora
        && Krea2LoraChoice.Selected is { Length: > 0 } lora
        && lora != NoKrea2LoraOption;

    private int _loraRefreshVersion;
    private string? _activeLoraWorkflow;

    // ComfyUI "Upscale after render" chain: visible only when a designated upscale workflow
    // exists (LoadImage-bearing, stem contains "upscale") and the selected workflow isn't
    // itself that workflow — an upscale never chains another upscale.
    [ObservableProperty]
    private bool _supportsUpscaleAfter;

    [ObservableProperty]
    private string _upscaleWorkflowDisplay = string.Empty;

    private bool _suppressUpscalePersist;
    // Monotonic tokens, same role as _checkpointRefreshVersion.
    private int _upscaleRefreshVersion;
    private int _inputImageRefreshVersion;
    private int _resolutionRefreshVersion;
    private int _denoiseRefreshVersion;

    // Upscale-factor picker: patches the UltimateSDUpscale upscale_by of whichever workflow
    // is in play — the selected workflow itself (standalone upscaling) or the chain target.
    // Options come from the workflow's baked value (first, = no patch) plus common factors.
    // The card's IsVisible binds to IsUpscaleFactorVisible, not SupportsUpscaleFactor: a factor
    // whose slot lives in the chain workflow is meaningless while "Upscale after render" is off.
    public PickerChoice UpscaleFactorChoice { get; }

    [ObservableProperty]
    private bool _supportsUpscaleFactor;

    private double? _workflowDefaultUpscaleFactor;
    // The workflow whose upscale_by the picker patches; doubles as the persistence key.
    private string? _upscaleFactorWorkflow;
    // True when that workflow IS the one being rendered (it owns the UltimateSDUpscale node).
    // False when the slot lives in the chain target, so the factor only takes effect while
    // "Upscale after render" is checked.
    private bool _upscaleFactorOwnsRender;
    // The picker's intent, kept even while it cannot apply (chain off) so re-checking the box
    // re-arms the factor without asking the user to pick it again.
    private double? _pickedUpscaleFactor;

    private static readonly double[] CommonUpscaleFactors = [1.5, 2.0, 3.0, 4.0];

    // Invariant on both sides — a de-DE "1,5×" label would round-trip as garbage.
    private static string FormatUpscaleFactor(double factor) =>
        factor.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    private static double? ParseUpscaleFactor(string? label) =>
        double.TryParse(
            label?.TrimEnd('×'), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor)
            ? factor
            : null;

    private void OnUpscaleFactorPicked(string value)
    {
        if (ParseUpscaleFactor(value) is not { } factor) return;

        // Remembered as intent first: with the chain off this pick is inert, but it must not be
        // forgotten — checking "Upscale after render" later arms it.
        _pickedUpscaleFactor = factor;
        ApplyUpscaleFactor();

        if (_upscaleFactorWorkflow is { } workflow)
        {
            _uiStateStore.PersistComfyUiUpscaleFactor(
                factor.ToString(CultureInfo.InvariantCulture), workflow);
        }
    }

    /// <summary>
    /// The factor the render pipeline must see: the picker's intent, but only when it can
    /// actually change pixels — either the workflow being rendered owns the upscale slot, or
    /// "Upscale after render" is on and the factor targets the chain workflow. Any other
    /// combination patches nothing (the patcher's "no UltimateSDUpscale node" no-op), and
    /// forwarding it would stamp a false "UpscaleBy:" line into the image metadata.
    /// Same sentinel convention as ComfyUiPreset: the baked default means no patch.
    /// </summary>
    private void ApplyUpscaleFactor()
    {
        Parameters.ComfyUiUpscaleFactor =
            _pickedUpscaleFactor is { } picked
            && picked != _workflowDefaultUpscaleFactor
            && (_upscaleFactorOwnsRender || Parameters.UpscaleAfterRender)
                ? picked
                : null;
    }

    /// <summary>
    /// Whether the factor card can do something right now: a slot must exist AND be reachable —
    /// its own workflow, or the chain target with the chain checked. Showing it otherwise is an
    /// editable control with no effect (and the source of the metadata lie this guards).
    /// </summary>
    public bool IsUpscaleFactorVisible =>
        SupportsUpscaleFactor && (_upscaleFactorOwnsRender || Parameters.UpscaleAfterRender);

    private void OnQualityPresetPicked(string value)
    {
        ApplyQualityPreset(value);
        if (ModelConstants.ComfyUi.IsId(Parameters.Model))
            _uiStateStore.PersistComfyUiPreset(value, ModelConstants.ComfyUi.WorkflowName(Parameters.Model));
    }

    private void ApplyQualityPreset(string value)
    {
        Parameters.ComfyUiPreset = value == _workflowDefaultPreset ? string.Empty : value;

        // Display-only: record the resolved preset (default OR picked) so the metadata and job
        // card report which preset rendered the image. Unlike ComfyUiPreset (empty = no patch),
        // this is set even when the pick equals the baked default — mirrors ComfyUiModelDisplay.
        Parameters.ComfyUiPresetDisplay = value;
    }

    private void OnKrea2LoraPicked(string value)
    {
        ApplyKrea2Lora(value);
        if (ModelConstants.ComfyUi.IsId(Parameters.Model))
            _uiStateStore.PersistComfyUiLora(value, ModelConstants.ComfyUi.WorkflowName(Parameters.Model));
    }

    private void ApplyKrea2Lora(string value)
    {
        var loraName = value == NoKrea2LoraOption ? string.Empty : value;
        Parameters.ComfyUiLora = loraName;
        Parameters.ComfyUiLoraDisplay = loraName;
    }

    /// <summary>
    /// True when the selected ComfyUI workflow edits its input images (they reach an
    /// <c>image_&lt;k&gt;</c> input), as opposed to img2img or upscaling. Gates the edit helper,
    /// whose instruction caption only an edit understands.
    /// </summary>
    [ObservableProperty]
    private bool _takesReferenceImages;

    /// <summary>
    /// A ComfyUI workflow containing a LoadImage node consumes an input image (img2img /
    /// upscale) — raise the provider's static capabilities for it so the Input Image card
    /// appears and the gallery's "Use as input" flow works.
    /// </summary>
    private async Task RefreshInputImageSupportAsync(string? modelValue)
    {
        var version = ++_inputImageRefreshVersion;
        try
        {
            // Non-ComfyUI models: the registry capabilities applied above are already final.
            if (!ModelConstants.ComfyUi.IsId(modelValue))
            {
                DispatchToUi(() =>
                {
                    if (version == _inputImageRefreshVersion) TakesReferenceImages = false;
                });
                return;
            }

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            var inputImageCount = await _checkpointService.GetWorkflowInputImageCountAsync(workflowName);
            var takesReferenceImages = inputImageCount > 0
                && await _checkpointService.GetWorkflowTakesReferenceImagesAsync(workflowName);
            if (version != _inputImageRefreshVersion) return;

            // This probe owns the ComfyUI image-cap truncation RefreshCapabilities deferred:
            // now the workflow-specific cap (one image per LoadImage node) is actually known.
            DispatchToUi(() =>
            {
                if (version != _inputImageRefreshVersion) return;
                // Capabilities and the attached-image collection stay on GeneratorViewModel
                // (they are model/registry concerns), so this probe reaches them through the
                // injected delegates. _capsAccessor() is read here rather than captured earlier
                // so the `with` expression applies to whatever the capability swap settled on,
                // and writing it still fires GVM's OnCapabilitiesChanged → InputImages plus the
                // NotifyPropertyChangedFor cascade (SupportsInputImage et al.).
                if (inputImageCount > 0)
                {
                    _capsSetter(_capsAccessor() with { ImagePrompt = true, MaxImageInputs = inputImageCount });
                }
                _truncateInputImages(inputImageCount);
                TakesReferenceImages = takesReferenceImages;
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Input-image support refresh failed Model={Model}", modelValue);
        }
    }

    /// <summary>
    /// The aspect-ratio and megapixel pickers patch a ResolutionSelector node. A workflow that
    /// instead scales its input image to a pixel count (img2img) keeps the megapixel picker, at its
    /// own value by default, and drops the aspect ratio, which the image sets. A workflow with
    /// neither sizes itself, so both pickers are hidden and no megapixels are sent. The same goes
    /// for a selector input that is linked to another node: its picker is hidden. One exported
    /// above 4 MP gets the higher megapixel values up to its own.
    /// </summary>
    internal async Task RefreshResolutionSupportAsync(string? modelValue)
    {
        var version = ++_resolutionRefreshVersion;
        try
        {
            // Non-ComfyUI models: the registry capabilities applied by RefreshCapabilities are final.
            if (!ModelConstants.ComfyUi.IsId(modelValue)) return;

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            var slot = await _checkpointService.GetWorkflowResolutionSlotAsync(workflowName);
            if (version != _resolutionRefreshVersion) return;

            if (slot is null)
            {
                _logger.LogInformation(
                    "Aspect-ratio and megapixel pickers hidden: workflow {Workflow} has no literal ResolutionSelector input "
                    + "and no single input-image ImageScaleToTotalPixels node",
                    workflowName);
            }

            DispatchToUi(() =>
            {
                if (version != _resolutionRefreshVersion) return;
                // The option list changes before Capabilities, as in RefreshCapabilities.
                if (slot?.BakedMegapixels is null)
                {
                    _applyResolutionOptions(null, null);
                    _capsSetter(_capsAccessor() with
                    {
                        AspectRatio = slot is { HasAspectRatio: true } && _capsAccessor().AspectRatio,
                        Resolutions = null
                    });
                }
                else
                {
                    var options = FallbackComfyUiDescriptor.MegapixelOptionsFor(slot.BakedMegapixels);
                    var workflowDefault = slot.HasAspectRatio
                        ? null
                        : FallbackComfyUiDescriptor.MegapixelOption(options, slot.BakedMegapixels);
                    _applyResolutionOptions(options, workflowDefault);
                    _capsSetter(_capsAccessor() with
                    {
                        AspectRatio = slot.HasAspectRatio && _capsAccessor().AspectRatio,
                        Resolutions = options
                    });
                }
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Resolution support refresh failed Model={Model}", modelValue);
        }
    }

    // Img2img strength: the workflow's single literal denoise, offered only where an input image
    // is encoded into the starting latent. Starts at the workflow's own value on every workflow
    // switch, like the LoRA strength; not persisted.
    internal const double MinDenoise = 0.1;
    internal const double MaxDenoise = 1.0;
    private const double DenoiseStep = 0.05;

    [ObservableProperty]
    private bool _supportsDenoise;

    /// <summary>The slider's raw value; Parameters gets it rounded to <see cref="DenoiseStep"/>.</summary>
    [ObservableProperty]
    private double _denoise = MaxDenoise;

    partial void OnDenoiseChanged(double value)
    {
        if (SupportsDenoise) Parameters.ComfyUiDenoise = SnapDenoise(value);
    }

    // The outer Round drops float noise such as 0.7000000000000001.
    private static double SnapDenoise(double value) =>
        Math.Round(Math.Round(Math.Clamp(value, MinDenoise, MaxDenoise) / DenoiseStep) * DenoiseStep, 2);

    internal async Task RefreshDenoiseSupportAsync(string? modelValue)
    {
        var version = ++_denoiseRefreshVersion;
        try
        {
            double? baked = null;
            if (ModelConstants.ComfyUi.IsId(modelValue))
            {
                baked = await _checkpointService.GetWorkflowDenoiseAsync(
                    ModelConstants.ComfyUi.WorkflowName(modelValue!));
                if (version != _denoiseRefreshVersion) return;
            }

            DispatchToUi(() =>
            {
                if (version != _denoiseRefreshVersion) return;
                if (baked is not { } value)
                {
                    SupportsDenoise = false;
                    // A stale strength must not linger in Clone() snapshots of other models.
                    Parameters.ComfyUiDenoise = null;
                    return;
                }

                SupportsDenoise = true;
                Denoise = SnapDenoise(value);
                // Explicit: Denoise may not have changed, so its handler may not have run.
                Parameters.ComfyUiDenoise = SnapDenoise(value);
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Denoise support refresh failed Model={Model}", modelValue);
        }
    }

    internal async Task RefreshUpscaleOptionAsync(string? modelValue)
    {
        var version = ++_upscaleRefreshVersion;
        try
        {
            if (!ModelConstants.ComfyUi.IsId(modelValue))
            {
                HideUpscaleOption(version);
                HideUpscaleFactorPicker(version);
                return;
            }

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            var upscaleWorkflow = await _checkpointService.FindUpscaleWorkflowNameAsync();
            var chainVisible = upscaleWorkflow is not null
                && !string.Equals(upscaleWorkflow, workflowName, StringComparison.OrdinalIgnoreCase);

            // Factor target: the selected workflow's own UltimateSDUpscale (standalone
            // upscaling) wins; otherwise the chain target's. Its name is also the persist key.
            var ownFactor = await _checkpointService.GetWorkflowUpscaleFactorAsync(workflowName);
            var factorWorkflow = ownFactor is not null ? workflowName
                : chainVisible ? upscaleWorkflow
                : null;
            var bakedFactor = ownFactor
                ?? (chainVisible
                    ? await _checkpointService.GetWorkflowUpscaleFactorAsync(upscaleWorkflow!)
                    : null);

            if (version != _upscaleRefreshVersion) return;

            if (!chainVisible)
            {
                HideUpscaleOption(version);
            }
            else
            {
                DispatchToUi(() =>
                {
                    if (version != _upscaleRefreshVersion) return;
                    _suppressUpscalePersist = true;
                    try
                    {
                        Parameters.UpscaleWorkflow = upscaleWorkflow!;
                        Parameters.UpscaleAfterRender = _uiStateStore.LoadComfyUiUpscaleAfter(workflowName);
                        UpscaleWorkflowDisplay = $"via {upscaleWorkflow}";
                        SupportsUpscaleAfter = true;
                    }
                    finally { _suppressUpscalePersist = false; }
                });
            }

            if (bakedFactor is null || factorWorkflow is null)
            {
                HideUpscaleFactorPicker(version);
                return;
            }

            DispatchToUi(() =>
            {
                if (version != _upscaleRefreshVersion) return;
                _workflowDefaultUpscaleFactor = bakedFactor.Value;
                _upscaleFactorWorkflow = factorWorkflow;
                // Whose slot gets patched decides when the factor is live: own workflow →
                // always; chain target → only while the chain is checked.
                _upscaleFactorOwnsRender = ownFactor is not null;
                var factors = new List<double> { bakedFactor.Value };
                factors.AddRange(CommonUpscaleFactors.Where(f => !factors.Contains(f)));
                UpscaleFactorChoice.SetOptions(factors.Select(FormatUpscaleFactor));
                // Restore a previous explicit pick for THIS workflow — but only when it's
                // still on offer; never invent a selection.
                var saved = ParseUpscaleFactor(_uiStateStore.LoadComfyUiUpscaleFactor(factorWorkflow));
                var target = saved is { } s && factors.Contains(s) ? s : bakedFactor.Value;
                UpscaleFactorChoice.Show(FormatUpscaleFactor(target));
                _pickedUpscaleFactor = target;
                // The baked default (= null sentinel) and the slot ownership may differ between
                // two workflows even when the label is the same.
                ApplyUpscaleFactor();
                SupportsUpscaleFactor = true;
                OnPropertyChanged(nameof(IsUpscaleFactorVisible));
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Upscale option refresh failed Model={Model}", modelValue);
        }
    }

    private void HideUpscaleFactorPicker(int? expectedVersion = null) => DispatchToUi(() =>
    {
        if (expectedVersion is { } v && v != _upscaleRefreshVersion) return;
        SupportsUpscaleFactor = false;
        UpscaleFactorChoice.SetOptions([]);
        UpscaleFactorChoice.Show(null);
        _workflowDefaultUpscaleFactor = null;
        _upscaleFactorWorkflow = null;
        _upscaleFactorOwnsRender = false;
        _pickedUpscaleFactor = null;
        // A stale factor must not linger in Clone() snapshots of other models.
        Parameters.ComfyUiUpscaleFactor = null;
        OnPropertyChanged(nameof(IsUpscaleFactorVisible));
    });

    private void HideUpscaleOption(int? expectedVersion = null) => DispatchToUi(() =>
    {
        if (expectedVersion is { } v && v != _upscaleRefreshVersion) return;
        _suppressUpscalePersist = true;
        try
        {
            SupportsUpscaleAfter = false;
            UpscaleWorkflowDisplay = string.Empty;
            // Stale chain state must not linger in Clone() snapshots of other models.
            Parameters.UpscaleAfterRender = false;
            Parameters.UpscaleWorkflow = string.Empty;
        }
        finally { _suppressUpscalePersist = false; }
    });

    internal async Task RefreshBakedModelAsync(string? modelValue)
    {
        var version = ++_checkpointRefreshVersion;
        try
        {
            if (!ModelConstants.ComfyUi.IsId(modelValue))
            {
                HideBakedModel(version);
                return;
            }

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            var slot = await _checkpointService.GetWorkflowModelSlotAsync(workflowName);
            if (version != _checkpointRefreshVersion) return;
            if (slot is null)
            {
                // Not an error: link-driven loaders, or a multi-UNET pairing with no single
                // model to name — but say so, or a missing model line looks like a bug.
                _logger.LogInformation(
                    "Baked-model display hidden: workflow {Workflow} has no unambiguous model loader "
                    + "(needs CheckpointLoaderSimple or exactly one UNETLoader with a literal name)",
                    workflowName);
                HideBakedModel(version);
                return;
            }

            DispatchToUi(() =>
            {
                if (version != _checkpointRefreshVersion) return;
                BakedModelName = slot.BakedName;
                CheckpointLabel = slot.Kind == ComfyUiLoaderKind.Unet ? "Diffusion model" : "Checkpoint";
                SupportsCheckpoint = true;
                // Display-only: the job card and metadata show which ComfyUI model produced
                // the image, not just the workflow filename.
                Parameters.ComfyUiModelDisplay = slot.BakedName;
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Baked-model refresh failed Model={Model}", modelValue);
        }
    }

    private void HideBakedModel(int? expectedVersion = null) => DispatchToUi(() =>
    {
        if (expectedVersion is { } v && v != _checkpointRefreshVersion) return;
        SupportsCheckpoint = false;
        BakedModelName = string.Empty;
        CheckpointLabel = "Checkpoint";
        // A stale model name must not linger in Clone() snapshots of other models.
        Parameters.ComfyUiModelDisplay = string.Empty;
    });

    internal async Task RefreshQualityPresetOptionsAsync(string? modelValue)
    {
        var version = ++_presetRefreshVersion;
        try
        {
            if (!ModelConstants.ComfyUi.IsId(modelValue))
            {
                HideQualityPresetPicker(version);
                return;
            }

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            var slot = await _checkpointService.GetWorkflowQualityPresetSlotAsync(workflowName);
            if (version != _presetRefreshVersion) return;
            if (slot is null)
            {
                // Not an error — most workflows simply have no (single) CustomCombo. Say so,
                // or a hidden picker looks like a bug.
                _logger.LogInformation(
                    "Preset picker hidden: workflow {Workflow} does not have exactly one "
                    + "CustomCombo node with a literal choice",
                    workflowName);
                HideQualityPresetPicker(version);
                return;
            }
            var baked = slot.BakedChoice;

            // Single UI update — the options live in the file, so unlike the checkpoint
            // picker there is no async second phase to wait for.
            DispatchToUi(() =>
            {
                if (version != _presetRefreshVersion) return;
                _workflowDefaultPreset = baked;
                QualityPresetChoice.SetOptions(
                    (string[])[baked, .. slot.Options.Where(o => !string.Equals(o, baked, StringComparison.Ordinal))]);
                // Restore a previous explicit pick for THIS workflow — but only when the
                // workflow still offers it; never invent a selection.
                var saved = _uiStateStore.LoadComfyUiPreset(workflowName);
                var target = saved is not null && QualityPresetChoice.Options.Contains(saved) ? saved : baked;
                QualityPresetChoice.Show(target);
                // Explicit: the same label on two workflows can mean "no patch" on one of them.
                ApplyQualityPreset(target);
                SupportsQualityPreset = true;
            });
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller — an unobserved throw here would be silent at best.
            _logger.LogWarning(ex, "Quality-preset options refresh failed Model={Model}", modelValue);
        }
    }

    private void HideQualityPresetPicker(int? expectedVersion = null) => DispatchToUi(() =>
    {
        if (expectedVersion is { } v && v != _presetRefreshVersion) return;
        SupportsQualityPreset = false;
        QualityPresetChoice.SetOptions([]);
        QualityPresetChoice.Show(null);
        _workflowDefaultPreset = null;
        // A stale preset must not linger in Clone() snapshots of other models.
        Parameters.ComfyUiPreset = string.Empty;
        Parameters.ComfyUiPresetDisplay = string.Empty;
    });

    internal async Task RefreshKrea2LoraOptionsAsync(string? modelValue)
    {
        var version = ++_loraRefreshVersion;
        var krea2Confirmed = false;
        try
        {
            if (!ModelConstants.ComfyUi.IsId(modelValue) || _comfyUiLoraService is null)
            {
                HideKrea2LoraPicker(version);
                return;
            }

            var workflowName = ModelConstants.ComfyUi.WorkflowName(modelValue!);
            // Do not let a previous Krea workflow's selection ride in Parameters while the
            // new workflow's local probe / host catalog request is still in flight.
            if (!string.Equals(_activeLoraWorkflow, workflowName, StringComparison.Ordinal))
            {
                DispatchToUi(() =>
                {
                    if (version != _loraRefreshVersion) return;
                    Parameters.ComfyUiLora = string.Empty;
                    Parameters.ComfyUiLoraDisplay = string.Empty;
                    Krea2LoraChoice.Show(null);
                });
            }
            krea2Confirmed = await _checkpointService.GetWorkflowIsKrea2Async(workflowName);
            if (version != _loraRefreshVersion) return;
            if (!krea2Confirmed)
            {
                HideKrea2LoraPicker(version);
                return;
            }

            DispatchToUi(() =>
            {
                if (version != _loraRefreshVersion) return;
                SupportsKrea2Lora = true;
                IsLoadingKrea2Loras = true;
                Krea2LoraStatusText = "Loading LoRAs from ComfyUI…";
            });

            var names = await _comfyUiLoraService.GetLoraNamesAsync();
            if (version != _loraRefreshVersion) return;

            DispatchToUi(() =>
            {
                if (version != _loraRefreshVersion) return;
                Krea2LoraChoice.SetOptions((string[])[NoKrea2LoraOption, .. names]);
                var saved = _uiStateStore.LoadComfyUiLora(workflowName);
                var target = string.Equals(saved, LegacyNoKrea2LoraOption, StringComparison.Ordinal)
                    ? NoKrea2LoraOption
                    : saved is not null && Krea2LoraChoice.Options.Contains(saved)
                        ? saved
                        : NoKrea2LoraOption;

                Krea2LoraChoice.Show(target);
                ApplyKrea2Lora(target);
                _activeLoraWorkflow = workflowName;
                SupportsKrea2Lora = true;
                IsLoadingKrea2Loras = false;
                Krea2LoraStatusText = names.Count == 0
                    ? "No LoRAs are installed on this ComfyUI host."
                    : null;
            });
        }
        catch (Exception ex)
        {
            if (version != _loraRefreshVersion) return;
            _logger.LogWarning(ex, "Krea-2 LoRA catalog refresh failed Model={Model}", modelValue);
            if (!krea2Confirmed)
            {
                HideKrea2LoraPicker(version);
                return;
            }

            DispatchToUi(() =>
            {
                if (version != _loraRefreshVersion) return;
                SupportsKrea2Lora = true;
                IsLoadingKrea2Loras = false;
                Krea2LoraChoice.SetOptions((string[])[NoKrea2LoraOption]);
                Krea2LoraChoice.Show(NoKrea2LoraOption);
                ApplyKrea2Lora(NoKrea2LoraOption);
                Krea2LoraStatusText =
                    "Couldn't load LoRAs. Check the ComfyUI server and authorization settings.";
            });
        }
    }

    [RelayCommand]
    private Task RefreshKrea2LorasAsync() => RefreshKrea2LoraOptionsAsync(Parameters.Model);

    private void HideKrea2LoraPicker(int? expectedVersion = null) => DispatchToUi(() =>
    {
        if (expectedVersion is { } v && v != _loraRefreshVersion) return;
        SupportsKrea2Lora = false;
        IsLoadingKrea2Loras = false;
        Krea2LoraChoice.SetOptions([]);
        Krea2LoraChoice.Show(null);
        Krea2LoraStatusText = null;
        Parameters.ComfyUiLora = string.Empty;
        Parameters.ComfyUiLoraDisplay = string.Empty;
        Parameters.ComfyUiLoraStrength = 1.0;
        _activeLoraWorkflow = null;
    });
}

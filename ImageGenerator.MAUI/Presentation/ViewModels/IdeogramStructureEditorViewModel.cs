using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.Common;
using ImageGenerator.MAUI.Presentation.Drawing;
using Microsoft.Extensions.Logging;
// MAUI's implicit usings bring in Microsoft.Maui.Controls.Element — disambiguate.
using Element = ImageGenerator.MAUI.Core.Domain.Ideogram.Element;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// Builds/edits an Ideogram V4 structured prompt visually. Two exits from one model:
/// Apply serializes COMPACT and writes it straight into the singleton generator VM's prompt
/// (Replicate's cog wants json_prompt as a string), "Save JSON to file" writes the same model
/// pretty-printed to disk for use outside this app. Transient like GalleryItemDetailViewModel;
/// MainPage's singleton VM state survives the round-trip.
/// </summary>
public partial class IdeogramStructureEditorViewModel : ObservableObject, IStatusOwner
{
    private readonly IJsonPromptFileService _fileService;
    private readonly IFileLauncher _fileLauncher;
    private readonly ILogger<IdeogramStructureEditorViewModel> _logger;
    private readonly GeneratorViewModel? _generator;
    private readonly GeneratorSettingsReader _settings;
    private readonly IEnrichRegionsLlmService? _enrich;

    /// <summary>Raised whenever anything the canvas renders may have changed. The page maps it to GraphicsView.Invalidate().</summary>
    public event Action? CanvasInvalidated;

    /// <summary>
    /// The generator VM is a DI singleton, so taking it here couples only the resolution
    /// write-through: a picker change in the editor must reach Parameters.Resolution
    /// immediately, not just on Apply — leaving via back navigation otherwise discards it.
    /// Optional so unit tests (and any future host) can construct the editor stand-alone.
    /// </summary>
    public IdeogramStructureEditorViewModel(
        IJsonPromptFileService fileService,
        IFileLauncher fileLauncher,
        ILogger<IdeogramStructureEditorViewModel> logger,
        GeneratorViewModel? generator = null,
        IEnrichRegionsLlmService? enrich = null,
        IUiStateStore? uiStateStore = null)
    {
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _fileLauncher = fileLauncher ?? throw new ArgumentNullException(nameof(fileLauncher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _generator = generator;
        _settings = new GeneratorSettingsReader(generator?.Settings);
        _enrich = enrich;

        // The enrich role's decision, in the same shared row as the other three. It opens on Local
        // because this page's Enrich button is one tap from a paid call and the role never remembered a
        // choice at all: as a tier it reopened on Sonnet on every navigation, so the free path was the
        // one that had to be chosen twice to be used once. It writes only ModelRole.Enrich keys.
        if (uiStateStore is not null && generator?.Settings is { } settings)
        {
            Enrichment = new ModelChoiceState(
                ModelRole.Enrich, uiStateStore, settings.TextModelSources, ModelProvider.Local,
                EnrichmentHelperFor,
                baseUrlFor: p => p == ModelProvider.Local ? _settings.OllamaBaseUrl : string.Empty);
        }

        // Mode snapshot is safe: this VM is transient (fresh per navigation) and the singleton
        // generator's model can't change while the editor is open. On a ComfyUI workflow the
        // output shape is picked via the ResolutionSelector's aspect-ratio combo strings, not
        // Ideogram's "WxH" list — the picker mirrors the generator's AR options then.
        IsAspectRatioMode = generator is not null
                            && Shared.Constants.ModelConstants.ComfyUi.IsId(generator.Parameters.Model);
        ResolutionOptions = IsAspectRatioMode
            ? (string[])[.. generator!.Pickers.AspectRatio.Options]
            : IdeogramV4Descriptor.AllResolutions;
        if (IsAspectRatioMode && ResolutionOptions.Count > 0)
        {
            // Field write: no change handler fires, so nothing is written back to the generator.
            _selectedResolution = ResolutionOptions[0];
        }

        Elements.CollectionChanged += OnElementsChanged;
        MarkSaved();
    }

    // --- Unsaved edits ---------------------------------------------------------------------

    /// <summary>
    /// Asks the user a yes/no question: title, message, accept button, cancel button. The page
    /// supplies it; without one the answer is no, so nothing gets overwritten unasked.
    /// </summary>
    public Func<string, string, string, string, Task<bool>>? Confirm { get; set; }

    // The content as last loaded, applied or exported. Comparing content means an edit that was
    // undone by hand does not count as unsaved.
    private string _savedContent = string.Empty;

    private const string NotFullyLoaded = "The editor could not load everything in the prompt box.";
    private const string OtherPrompt = "The prompt box holds a different prompt, not this picture's caption.";

    // Why Apply must ask first: the prompt box holds something this editor did not take over
    // completely (plain text, broken JSON, an edit caption, unknown fields) or did not load at all.
    // Null when Apply loses nothing.
    private string? _whyApplyAsks;

    private bool HasChangedContent => Content() != _savedContent;

    /// <summary>True when leaving the page would lose edits or an enrichment nobody accepted yet.</summary>
    public bool HasUnsavedEdits => HasChangedContent || HasEnrichPreview;

    private void MarkSaved() => _savedContent = Content();

    // The caption plus the style fields, which the caption leaves out while they are switched off.
    private string Content() => string.Join('\n',
    [
        V4JsonPromptSerializer.Serialize(BuildModel()),
        Aesthetics.Trim(), Lighting.Trim(), Medium.Trim(), ArtStyle.Trim(), PhotoStyle.Trim(),
        .. ElementItemViewModel.ParsePalette(StylePaletteText) ?? []
    ]);

    /// <summary>True when the page may close: nothing to lose, or the user agreed to lose it.</summary>
    public async Task<bool> ConfirmLeaveAsync() =>
        !HasUnsavedEdits
        || await ConfirmAsync("Discard changes?",
            HasChangedContent
                ? "Your edits have not been applied to the prompt and will be lost."
                : "The new descriptions from Enrich have not been accepted and will be lost.",
            "Discard", "Keep editing");

    private Task<bool> ConfirmAsync(string title, string message, string accept, string cancel) =>
        Confirm?.Invoke(title, message, accept, cancel) ?? Task.FromResult(false);

    /// <summary>
    /// True when the host model is a ComfyUI workflow: the picker lists aspect-ratio combo
    /// strings ("3:4 (Portrait Standard)") instead of Ideogram resolutions, and picks write
    /// through to the generator's AspectRatio.
    /// </summary>
    public bool IsAspectRatioMode { get; }

    public string ResolutionPickerTitle => IsAspectRatioMode ? "Aspect ratio" : "Target resolution";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _highLevelDescription = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _background = string.Empty;

    // Style card. IncludeStyle gates whether style_description is emitted at all; IsPhoto
    // swaps which of the mutually exclusive art_style / photo fields is editable + emitted.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private bool _includeStyle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _aesthetics = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _lighting = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _medium = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsArtStyle))]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private bool _isPhoto;

    public bool IsArtStyle => !IsPhoto;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _artStyle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _photoStyle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StylePaletteSwatches))]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _stylePaletteText = string.Empty;

    // Mirrors ElementItemViewModel.OnPaletteTextChanged: uppercase live so the Entry's
    // OneWay binding rewrites typed lowercase hex; equality stops the re-entrant set.
    partial void OnStylePaletteTextChanged(string value)
    {
        var normalized = value.ToUpperInvariant();
        if (normalized != value) StylePaletteText = normalized;
    }

    /// <summary>Renderable chips for the style palette text (unparseable entries skipped).</summary>
    public IReadOnlyList<PaletteSwatch> StylePaletteSwatches => PaletteSwatches.From(StylePaletteText);

    public ObservableCollection<ElementItemViewModel> Elements { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedElement))]
    private ElementItemViewModel? _selectedElement;

    public bool HasSelectedElement => SelectedElement is not null;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private StatusKind _statusKind = StatusKind.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExportedPath))]
    private string? _exportedPath;

    public bool HasExportedPath => !string.IsNullOrEmpty(ExportedPath);

    // --- Region-aware enrichment ----------------------------------------------------------
    // "Enrich from layout" asks an LLM to rewrite each element's desc against deterministic spatial
    // facts (RegionGraph). The result lands in a preview the user accepts or discards; accept copies
    // ONLY the descs onto the live elements (bbox/text/palette/selection untouched).

    /// <summary>
    /// Which model enriches, picked in one shared row: provider, model, refresh and status together, with
    /// the choice remembered under <see cref="ModelRole.Enrich"/>. Null when the page was built without a
    /// host generator to read settings from — enrichment then refuses rather than calling a model nobody
    /// chose.
    /// </summary>
    public ModelChoiceState? Enrichment { get; }

    /// <summary>
    /// What the row says about the provider currently picked: whether a key gets billed, and which, is
    /// a fact about the provider, not about the page.
    /// </summary>
    private static string? EnrichmentHelperFor(ModelProvider provider) => provider switch
    {
        ModelProvider.Local =>
            "Free — runs on the Ollama server configured in Settings, the same server AI mutation uses. Nothing here leaves this machine.",
        ModelProvider.Anthropic =>
            "Set the Anthropic API key in Settings. The caption and its marked regions are sent to Anthropic and billed per token by the model you pick.",
        ModelProvider.OpenRouter =>
            "Set the OpenRouter API key in Settings. The caption and its marked regions are routed by OpenRouter; which models are offered comes from your key.",
        _ => null
    };

    /// <summary>The host generator, exposed so the page can reuse the shared Ollama model picker.</summary>
    public GeneratorViewModel? Generator => _generator;

    /// <summary>True while a model call is in flight — gates the button + shows the cancel affordance.</summary>
    [ObservableProperty]
    private bool _isEnriching;

    /// <summary>True when a finished enrichment is staged for review (Accept/Discard).</summary>
    [ObservableProperty]
    private bool _hasEnrichPreview;

    /// <summary>Per-element original→new desc rows shown in the preview card.</summary>
    public ObservableCollection<EnrichPreviewItemViewModel> EnrichPreview { get; } = [];

    // The validated candidate behind the preview; descs are copied off it on Accept. Kept typed
    // (not serialized) so Accept can line elements up by index without a re-parse.
    private V4JsonPrompt? _enrichCandidate;
    private CancellationTokenSource? _enrichCts;

    // --- Target resolution / canvas shape -------------------------------------------------
    // The bbox grid is always 0–1000 per axis (schema constant), but the canvas mirrors the
    // target image's aspect ratio so boxes preview where they'll actually land. The picker is
    // seeded from the generator's current resolution and handed back on Apply.

    /// <summary>Side of the square the canvas is fitted into until the page reports the real stage size.</summary>
    public const double CanvasFitBox = 480;

    private double _stageWidth = CanvasFitBox;
    private double _stageHeight = CanvasFitBox;

    /// <summary>Ctor-assigned: Ideogram's resolution list, or the generator's AR combos in <see cref="IsAspectRatioMode"/>.</summary>
    public IReadOnlyList<string> ResolutionOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanvasNote))]
    private string _selectedResolution = IdeogramV4Descriptor.AutoResolution;

    [ObservableProperty]
    private double _canvasWidthRequest = CanvasFitBox;

    [ObservableProperty]
    private double _canvasHeightRequest = CanvasFitBox;

    // Guards the write-through below during SetIncomingResolution: seeding reflects the
    // generator's CURRENT state (or the Auto fallback for unknown values) and must not be
    // written back as if the user picked it — the Auto fallback would otherwise overwrite
    // a saved choice just by opening the editor.
    private bool _suppressGeneratorSync;

    partial void OnSelectedResolutionChanged(string value)
    {
        UpdateCanvasRequest();
        CanvasInvalidated?.Invoke();

        // Write the pick through to the generator immediately so it survives leaving the
        // editor WITHOUT Apply (back navigation carries nothing). It goes in as a user pick on
        // the generator's own picker, which persists it and ignores a value that model does not
        // offer. In AR mode the pick is an aspect-ratio combo string, never a resolution.
        if (_suppressGeneratorSync || _generator is null) return;
        if (IsAspectRatioMode)
            _generator.Pickers.AspectRatio.Selected = value;
        else
            _generator.Pickers.Resolution.Selected = value;
    }

    /// <summary>
    /// The space the canvas may fill, in device-independent pixels. There is no minimum: a canvas
    /// larger than its stage would cover the controls around it.
    /// </summary>
    public void SetCanvasStageSize(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
        if (Math.Abs(width - _stageWidth) < 0.5 && Math.Abs(height - _stageHeight) < 0.5) return;

        _stageWidth = width;
        _stageHeight = height;
        UpdateCanvasRequest();
        CanvasInvalidated?.Invoke();
    }

    private void UpdateCanvasRequest()
    {
        // A picture keeps its own shape whatever the picker says: the boxes were placed on it.
        // "Auto" (Ideogram picks the AR itself) or anything unparseable -> square preview.
        var aspectRatio = PictureRatio ?? PickedRatio ?? 1;
        var canvasHeight = Math.Min(_stageHeight, _stageWidth / aspectRatio);
        CanvasWidthRequest = canvasHeight * aspectRatio;
        CanvasHeightRequest = canvasHeight;
    }

    private double? PickedRatio =>
        (IsAspectRatioMode
            ? CanvasCoordinateMapper.TryParseAspectRatioLabel(SelectedResolution, out var width, out var height)
            : CanvasCoordinateMapper.TryParseResolution(SelectedResolution, out width, out height))
            ? (double)width / height
            : null;

    // --- Picture behind the boxes ------------------------------------------------------------

    /// <summary>The saved image shown under the boxes; null for an empty canvas.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicture), nameof(PicturePath), nameof(CanvasNote))]
    private EditorPicture? _picture;

    public bool HasPicture => Picture is not null;
    public string? PicturePath => Picture?.Path;

    /// <summary>0 hides the picture, 1 shows it in full strength.</summary>
    [ObservableProperty]
    private double _pictureOpacity = 0.7;

    private double? PictureRatio => Picture is { } p ? (double)p.Width / p.Height : null;

    /// <summary>What gives the canvas its shape, and whether the next render will have another one.</summary>
    public string CanvasNote
    {
        get
        {
            if (Picture is not { } p) return $"Layout grid: {V4JsonPrompt.CanvasSize} × {V4JsonPrompt.CanvasSize}";
            var note = $"Shape of the picture: {p.Width} × {p.Height}";
            // Sizes are rounded to the model's pixel grid, so the same ratio differs by a little.
            return PickedRatio is { } picked && Math.Abs(picked / PictureRatio!.Value - 1) > 0.03
                ? note + ". New images get the shape picked on the right."
                : note;
        }
    }

    partial void OnPictureChanged(EditorPicture? value)
    {
        UpdateCanvasRequest();
        CanvasInvalidated?.Invoke();
    }

    [RelayCommand]
    private void RemovePicture() => Picture = null;

    /// <summary>
    /// Takes the gallery's hand-off, if there is one. Call after <see cref="LoadFromJson"/>, which
    /// then got the picture's caption instead of the prompt box.
    /// </summary>
    public void TakePendingPicture(string? caption)
    {
        if (_generator?.Navigation.PendingEditorPicture is not { } picture) return;
        _generator.Navigation.PendingEditorPicture = null;

        Picture = picture;
        var prompt = _generator.Parameters.Prompt;
        if (string.IsNullOrWhiteSpace(prompt))
            _whyApplyAsks = null;
        else if (prompt.Trim() != caption?.Trim())
            _whyApplyAsks = OtherPrompt;
    }

    /// <summary>
    /// Seeds the picker from the generator's resolution (or, in AR mode, aspect-ratio) query
    /// param; unknown values fall back to Auto / the first AR option.
    /// </summary>
    public void SetIncomingResolution(string? resolution)
    {
        _suppressGeneratorSync = true;
        try
        {
            SelectedResolution = resolution is not null && ResolutionOptions.Contains(resolution)
                ? resolution
                : IsAspectRatioMode && ResolutionOptions.Count > 0
                    ? ResolutionOptions[0]
                    : IdeogramV4Descriptor.AutoResolution;
        }
        finally { _suppressGeneratorSync = false; }
    }

    // --- Style-field suggestion lists -------------------------------------------------------
    // Doc-sourced (ideogram-oss/ideogram4 docs/prompting.md examples + developer.ideogram.ai
    // llms-full.txt). Medium is the model's trained vocabulary; the rest are free-form example
    // phrases — the pickers INSERT into the Entries, they never constrain them.

    public IReadOnlyList<string> MediumSuggestions { get; } =
        (string[])["photograph", "illustration", "3d_render", "painting", "graphic_design"];

    public IReadOnlyList<string> ArtStyleSuggestions { get; } =
        (string[])["flat vector illustration, bold outlines",
         "flat vector design, generous whitespace, sans-serif typography",
         "oil painting"];

    public IReadOnlyList<string> PhotoStyleSuggestions { get; } =
        (string[])["35mm, f/1.4, bokeh",
         "shallow depth of field, sharp focus, eye-level, telephoto",
         "wide angle, f/8, long exposure"];

    public IReadOnlyList<string> LightingSuggestions { get; } =
        (string[])["golden hour, rim light, dramatic shadows",
         "golden hour backlighting, warm atmospheric haze",
         "overcast daylight, diffused, soft subtle shadows",
         "low-key, deep shadows",
         "soft natural window light"];

    public IReadOnlyList<string> AestheticsSuggestions { get; } =
        (string[])["moody, cinematic, desaturated",
         "saturated primary colors, rule of thirds, joyful and triumphant",
         "serene, warm, golden hour",
         "minimal, professional, geometric",
         "warm, cozy, nostalgic"];

    // --- RGB color picker (shared by the style and element palettes) -----------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickerHex))]
    [NotifyPropertyChangedFor(nameof(PickerPreviewColor))]
    private int _pickerRed = 181;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickerHex))]
    [NotifyPropertyChangedFor(nameof(PickerPreviewColor))]
    private int _pickerGreen = 50;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PickerHex))]
    [NotifyPropertyChangedFor(nameof(PickerPreviewColor))]
    private int _pickerBlue = 43;

    public string PickerHex => PaletteSwatches.ToHex(PickerRed, PickerGreen, PickerBlue);

    public Color PickerPreviewColor => Color.FromArgb(PickerHex);

    [RelayCommand]
    private void AddPickerColorToStyle()
    {
        if (PaletteSwatches.Contains(StylePaletteText, PickerHex))
        {
            SetStatus($"{PickerHex} is already in the style palette.", StatusKind.Warning);
            return;
        }
        if (StylePaletteSwatches.Count >= StyleDescription.MaxPaletteColors)
        {
            SetStatus($"Style palette is full ({StyleDescription.MaxPaletteColors} colors max).", StatusKind.Warning);
            return;
        }
        StylePaletteText = PaletteSwatches.Append(StylePaletteText, PickerHex);
        IncludeStyle = true; // a palette only ships inside style_description
    }

    [RelayCommand]
    private void AddPickerColorToElement()
    {
        if (SelectedElement is null) return;
        if (PaletteSwatches.Contains(SelectedElement.PaletteText, PickerHex))
        {
            SetStatus($"{PickerHex} is already in the element palette.", StatusKind.Warning);
            return;
        }
        if (SelectedElement.Swatches.Count >= Element.MaxPaletteColors)
        {
            SetStatus($"Element palette is full ({Element.MaxPaletteColors} colors max).", StatusKind.Warning);
            return;
        }
        SelectedElement.PaletteText = PaletteSwatches.Append(SelectedElement.PaletteText, PickerHex);
    }

    [RelayCommand]
    private void RemoveStyleColor(string hex) =>
        StylePaletteText = PaletteSwatches.RemoveFirst(StylePaletteText, hex);

    [RelayCommand]
    private void RemoveElementColor(string hex)
    {
        if (SelectedElement is null) return;
        SelectedElement.PaletteText = PaletteSwatches.RemoveFirst(SelectedElement.PaletteText, hex);
    }

    partial void OnSelectedElementChanged(ElementItemViewModel? oldValue, ElementItemViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        CanvasInvalidated?.Invoke();
    }

    private void OnElementsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Track per-item edits (bbox sliders, desc) so the canvas stays live while typing.
        if (e.OldItems is not null)
            foreach (ElementItemViewModel item in e.OldItems) item.PropertyChanged -= OnElementItemChanged;
        if (e.NewItems is not null)
            foreach (ElementItemViewModel item in e.NewItems) item.PropertyChanged += OnElementItemChanged;
        OnPropertyChanged(nameof(JsonPreview));
        CanvasInvalidated?.Invoke();
    }

    private void OnElementItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(JsonPreview));
        CanvasInvalidated?.Invoke();
    }

    /// <summary>
    /// Seeds the editor from the prompt box content handed over via the Shell route. Anything
    /// that isn't a parseable structured prompt (plain-text prompt, garbage, empty) starts a
    /// fresh template — never throws, the user just gets a status note. Whenever something in the
    /// prompt box was not taken over, Apply asks before it replaces the prompt.
    /// </summary>
    public void LoadFromJson(string? json)
    {
        LoadCaption(json);
        MarkSaved();
    }

    private void LoadCaption(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            SetStatus("Building a new structured prompt.", StatusKind.Info);
            return;
        }

        try
        {
            var model = V4JsonPromptSerializer.Deserialize(json);
            if (!V4JsonPromptSerializer.IsGenerationCaption(json))
            {
                _whyApplyAsks = NotFullyLoaded;
                SetStatus(
                    (InstructionCaption.LooksLikeInstructionCaption(json)
                        ? "The prompt box holds an edit caption, which this editor cannot show."
                        : "The prompt box holds JSON in a format this editor does not know.")
                    + " Starting fresh; Apply asks before it replaces it.", StatusKind.Warning);
                return;
            }

            HighLevelDescription = model.HighLevelDescription;
            Background = model.CompositionalDeconstruction.Background;

            if (model.StyleDescription is { } style)
            {
                IncludeStyle = true;
                Aesthetics = style.Aesthetics ?? string.Empty;
                Lighting = style.Lighting ?? string.Empty;
                Medium = style.Medium ?? string.Empty;
                IsPhoto = !string.IsNullOrWhiteSpace(style.Photo);
                ArtStyle = style.ArtStyle ?? string.Empty;
                PhotoStyle = style.Photo ?? string.Empty;
                StylePaletteText = style.ColorPalette is { Count: > 0 } ? string.Join(", ", style.ColorPalette) : string.Empty;
            }

            foreach (var element in model.CompositionalDeconstruction.Elements)
                Elements.Add(ElementItemViewModel.FromElement(element));

            SelectedElement = Elements.FirstOrDefault();
            _whyApplyAsks = V4JsonPromptSerializer.HoldsAllOf(json, BuildModel()) ? null : NotFullyLoaded;
            if (_whyApplyAsks is not null)
                SetStatus($"Loaded {Elements.Count} element(s), but the prompt holds content this editor cannot keep. "
                          + "Apply asks before it replaces it.", StatusKind.Warning);
            else
                SetStatus($"Loaded structured prompt with {Elements.Count} element(s).", StatusKind.Info);
        }
        catch (V4JsonPromptParseException ex)
        {
            _whyApplyAsks = NotFullyLoaded;
            _logger.LogInformation(ex, "IdeogramStructureEditorVM.{Op}: prompt box content not parseable, starting fresh", "LoadFromJson");
            SetStatus("Prompt box content isn't a structured prompt — starting fresh. Apply asks before it replaces it.", StatusKind.Warning);
        }
    }

    /// <summary>Assembles the typed model from the editable surface. Pure; never throws on bad input.</summary>
    public V4JsonPrompt BuildModel() => new()
    {
        HighLevelDescription = HighLevelDescription.Trim(),
        StyleDescription = IncludeStyle
            ? new StyleDescription
            {
                Aesthetics = NullIfBlank(Aesthetics),
                Lighting = NullIfBlank(Lighting),
                Medium = NullIfBlank(Medium),
                ArtStyle = IsPhoto ? null : NullIfBlank(ArtStyle),
                Photo = IsPhoto ? NullIfBlank(PhotoStyle) : null,
                ColorPalette = ElementItemViewModel.ParsePalette(StylePaletteText)
            }
            : null,
        CompositionalDeconstruction = new CompositionalDeconstruction
        {
            Background = Background.Trim(),
            Elements = [.. Elements.Select(e => e.ToElement())]
        }
    };

    public string JsonPreview => V4JsonPromptSerializer.Serialize(BuildModel(), indented: true);

    /// <summary>Snapshot for the drawable; pulled on every draw via the BoxesProvider hook.</summary>
    public IReadOnlyList<CanvasBox> BuildCanvasBoxes() =>
    (CanvasBox[])[
        .. Elements
            .Where(e => e.HasBbox)
            .Select(e => new CanvasBox(
                [e.YMin, e.XMin, e.YMax, e.XMax],
                e.Summary,
                e.IsText,
                ReferenceEquals(e, SelectedElement)))
    ];

    // --- Canvas gestures (Phase 2: drag-move + corner-resize) ------------------------------
    // The page maps GraphicsView Start/Drag/End/CancelInteraction onto these three methods;
    // all state and math live here so the gestures are unit-testable without MAUI.

    /// <summary>Pointer-to-handle hit radius in pixels (pixel space so the AR can't stretch it).</summary>
    private const float HandleTouchRadius = 14f;

    /// <summary>Smallest box edge a resize can produce, in grid units.</summary>
    public const int MinBoxSize = 20;

    private enum CanvasGesture { None, Move, Resize }

    private CanvasGesture _gesture = CanvasGesture.None;
    private ElementItemViewModel? _gestureTarget;
    private BboxCorner _resizeCorner;
    // Move: pointer grid position minus the box's min corner at press time, so the box
    // follows the grab point instead of jumping its origin onto the pointer.
    private int _grabOffsetX;
    private int _grabOffsetY;

    /// <summary>
    /// Press: a corner handle of the SELECTED box wins first (so handles stay grabbable over
    /// an overlapping box's body) and begins a resize; otherwise the topmost (last-added)
    /// containing box is selected and begins a move; empty canvas keeps the selection.
    /// </summary>
    public void CanvasPointerPressed(float pixelX, float pixelY, float canvasWidth, float canvasHeight)
    {
        if (SelectedElement is { HasBbox: true } selected
            && CanvasCoordinateMapper.HitCorner(
                [selected.YMin, selected.XMin, selected.YMax, selected.XMax],
                pixelX, pixelY, canvasWidth, canvasHeight, HandleTouchRadius) is { } corner)
        {
            _gesture = CanvasGesture.Resize;
            _gestureTarget = selected;
            _resizeCorner = corner;
            return;
        }

        var gridX = CanvasCoordinateMapper.PixelsToGrid(pixelX, canvasWidth);
        var gridY = CanvasCoordinateMapper.PixelsToGrid(pixelY, canvasHeight);

        var hit = Elements
            .Where(e => e.HasBbox)
            .LastOrDefault(e => CanvasCoordinateMapper.BboxContains([e.YMin, e.XMin, e.YMax, e.XMax], gridX, gridY));

        if (hit is null) return;

        SelectedElement = hit;
        _gesture = CanvasGesture.Move;
        _gestureTarget = hit;
        _grabOffsetX = gridX - hit.XMin;
        _grabOffsetY = gridY - hit.YMin;
    }

    /// <summary>
    /// Drag: moves or resizes the gesture target. A no-op without an active press — some
    /// platforms surface drag events without one, and stale drags after release must die.
    /// </summary>
    public void CanvasPointerDragged(float pixelX, float pixelY, float canvasWidth, float canvasHeight)
    {
        if (_gesture == CanvasGesture.None || _gestureTarget is null) return;

        var gridX = CanvasCoordinateMapper.PixelsToGrid(pixelX, canvasWidth);
        var gridY = CanvasCoordinateMapper.PixelsToGrid(pixelY, canvasHeight);
        var target = _gestureTarget;

        if (_gesture == CanvasGesture.Move)
        {
            // Preserve the size exactly; clamp the box as a whole onto the grid.
            var boxWidth = target.XMax - target.XMin;
            var boxHeight = target.YMax - target.YMin;
            var newXMin = Math.Clamp(gridX - _grabOffsetX, 0, V4JsonPrompt.CanvasSize - boxWidth);
            var newYMin = Math.Clamp(gridY - _grabOffsetY, 0, V4JsonPrompt.CanvasSize - boxHeight);
            // Order matters: when moving right/down, write the max first so min/max never
            // momentarily invert for the live canvas + sliders.
            if (newXMin >= target.XMin) { target.XMax = newXMin + boxWidth; target.XMin = newXMin; }
            else { target.XMin = newXMin; target.XMax = newXMin + boxWidth; }
            if (newYMin >= target.YMin) { target.YMax = newYMin + boxHeight; target.YMin = newYMin; }
            else { target.YMin = newYMin; target.YMax = newYMin + boxHeight; }
            return;
        }

        // Resize: the dragged corner follows the pointer; the opposite corner stays pinned.
        // Clamps enforce the grid bounds and a minimum edge so corners can't cross over.
        // The Min/Max guards keep the clamp ranges valid for hand-authored boxes that are
        // already smaller than MinBoxSize or pinned at a grid edge.
        var maxForYMin = Math.Max(0, target.YMax - MinBoxSize);
        var maxForXMin = Math.Max(0, target.XMax - MinBoxSize);
        var minForYMax = Math.Min(V4JsonPrompt.CanvasSize, target.YMin + MinBoxSize);
        var minForXMax = Math.Min(V4JsonPrompt.CanvasSize, target.XMin + MinBoxSize);
        switch (_resizeCorner)
        {
            case BboxCorner.TopLeft:
                target.YMin = Math.Clamp(gridY, 0, maxForYMin);
                target.XMin = Math.Clamp(gridX, 0, maxForXMin);
                break;
            case BboxCorner.TopRight:
                target.YMin = Math.Clamp(gridY, 0, maxForYMin);
                target.XMax = Math.Clamp(gridX, minForXMax, V4JsonPrompt.CanvasSize);
                break;
            case BboxCorner.BottomLeft:
                target.YMax = Math.Clamp(gridY, minForYMax, V4JsonPrompt.CanvasSize);
                target.XMin = Math.Clamp(gridX, 0, maxForXMin);
                break;
            case BboxCorner.BottomRight:
                target.YMax = Math.Clamp(gridY, minForYMax, V4JsonPrompt.CanvasSize);
                target.XMax = Math.Clamp(gridX, minForXMax, V4JsonPrompt.CanvasSize);
                break;
        }
    }

    /// <summary>Release/cancel: ends the active gesture (subsequent drags are no-ops).</summary>
    public void CanvasPointerReleased()
    {
        _gesture = CanvasGesture.None;
        _gestureTarget = null;
    }

    [RelayCommand]
    private void AddObjElement() => AddElement(Element.ObjType);

    [RelayCommand]
    private void AddTextElement() => AddElement(Element.TextType);

    private void AddElement(string type)
    {
        // Stagger default boxes so consecutive adds don't stack invisibly on top of each other.
        var offset = Math.Min(Elements.Count * 40, 200);
        var item = new ElementItemViewModel(type)
        {
            HasBbox = true,
            YMin = 250 + offset,
            XMin = 250 + offset,
            YMax = Math.Min(750 + offset, V4JsonPrompt.CanvasSize),
            XMax = Math.Min(750 + offset, V4JsonPrompt.CanvasSize)
        };
        Elements.Add(item);
        SelectedElement = item;
    }

    [RelayCommand]
    private void DeleteSelectedElement()
    {
        if (SelectedElement is null) return;
        var index = Elements.IndexOf(SelectedElement);
        Elements.Remove(SelectedElement);
        SelectedElement = Elements.Count > 0 ? Elements[Math.Min(index, Elements.Count - 1)] : null;
    }

    /// <summary>
    /// Validate → serialize compact → write straight into the singleton generator VM, then pop.
    /// Blocks on validation errors so an incomplete model can never reach the prompt box (the
    /// 422 stays dead). Deliberately NOT a query-param hand-off: Shell re-applies a page's
    /// string query parameters on every back navigation, so a "//MainPage?ideogramJson=…"
    /// route resurrected the stale JSON whenever the user later backed out of the editor.
    /// </summary>
    [RelayCommand]
    private async Task ApplyAsync()
    {
        var model = BuildModel();
        if (!ReportValidation(model)) return;

        if (_whyApplyAsks is { } reason && !await ConfirmAsync("Replace the current prompt?",
                reason + " Apply replaces all of it with the caption built here.", "Replace", "Cancel"))
            return;

        // Asked before the prompt is written, so "Keep editing" leaves the prompt as it was.
        if (HasEnrichPreview && !await ConfirmAsync("Apply without the new descriptions?",
                "The new descriptions from Enrich have not been accepted and will be lost.",
                "Apply", "Keep editing"))
            return;

        ClearEnrichPreview();
        ApplyToGenerator(V4JsonPromptSerializer.Serialize(model));
        _whyApplyAsks = null;
        MarkSaved();
        await NavigateAsync("..", "Apply", "Couldn't return to the generator");
    }

    /// <summary>
    /// The Apply hand-off: compact JSON becomes the prompt, the structured-JSON toggle turns
    /// on so the descriptor ships it as json_prompt. Internal so tests can pin the contract
    /// without Shell. In AR mode SelectedResolution is an aspect-ratio combo string that the
    /// generator's resolution picker does not offer, so it is ignored there; the live
    /// write-through already delivered the pick.
    /// </summary>
    internal void ApplyToGenerator(string compactJson)
    {
        if (_generator is null) return;
        _generator.Parameters.Prompt = compactJson;
        _generator.Parameters.UseJsonPrompt = true;
        _generator.Pickers.Resolution.Selected = SelectedResolution;
    }

    /// <summary>
    /// Hand the current model to the mutation engine. Unlike Apply this stashes the <b>typed</b>
    /// model on the generator (not a serialized string) so any per-element <c>Element.SlotTag</c>
    /// survives the hop — the engine reads explicit tags only off the typed base. Validated first
    /// so an incomplete model can't reach a mutation run.
    /// </summary>
    [RelayCommand]
    private async Task MutateAsync()
    {
        if (_generator is null) return;

        var model = BuildModel();
        if (!ReportValidation(model)) return;

        _generator.Navigation.PendingMutationBase = model;
        await NavigateAsync("mutation-engine", "Mutate", "Couldn't open the mutation engine");
    }

    [RelayCommand]
    private Task CancelAsync() => NavigateAsync("..", "Cancel");

    /// <summary>
    /// Shared navigate-and-report for the editor's shell hops. Logs any failure under the given
    /// <paramref name="op"/>; when <paramref name="failureStatus"/> is non-null it also surfaces
    /// "&lt;failureStatus&gt;: &lt;message&gt;" in the status area. Cancel logs only, so it passes null.
    /// </summary>
    private async Task NavigateAsync(string route, string op, string? failureStatus = null)
    {
        try
        {
            await Shell.Current.GoToAsync(route);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorVM.{Op}", op);
            if (failureStatus is not null)
                SetStatus($"{failureStatus}: {ex.Message}", StatusKind.Error);
        }
    }

    /// <summary>
    /// Region-aware enrichment: compute spatial facts deterministically, ask the model to rewrite each
    /// element's desc against them, and stage the result as a preview. Validated first (same gate as
    /// Apply/Mutate) so an incomplete model never reaches the model. No-op when the service is absent.
    /// </summary>
    [RelayCommand]
    private async Task EnrichFromLayoutAsync()
    {
        if (_enrich is null || IsEnriching) return;

        var model = BuildModel();
        if (!ReportValidation(model)) return;

        // Enrichment runs on the shared role row: provider and model read from it, the pick persists
        // through it, and the service is handed a target instead of reaching into four settings for a model
        // and a URL of its own - which is where a tier's two jobs (name a provider, name a model) stopped
        // being one word.
        //
        // A row that does not exist is the one failure this page can name: no host to read settings through,
        // so nobody to ask. A row with no model picked is deliberately NOT checked here. The service already
        // answers that in words, worded per provider, and a page repeating the question in its own words is
        // how two answers to one question start.
        if (Enrichment is not { } row)
        {
            SetStatus(
                "Model settings are unavailable in this build, so enrichment cannot tell who would answer. "
                + "Open the generator and try again.", StatusKind.Error);
            return;
        }

        ClearEnrichPreview();
        IsEnriching = true;
        _enrichCts = new CancellationTokenSource();
        try
        {
            // Read once, at the moment of the call: the row beside this button can be moved while a run is
            // in flight, and an enrichment must be answered by the model it was asked of. No running status
            // is written here - enrichment never had one, and the row is where a run's model now shows.
            var target = row.Target;
            var result = await _enrich.EnrichAsync(model, target, _enrichCts.Token);
            if (!result.Success || result.Prompt is null)
            {
                SetStatus(result.Error ?? "The enrichment didn't return a result.", StatusKind.Error);
                return;
            }

            _enrichCandidate = result.Prompt;
            BuildEnrichPreview(model, result.Prompt);
            HasEnrichPreview = EnrichPreview.Count > 0;
            SetStatus(HasEnrichPreview
                ? "Enrichment ready — review the new descriptions, then Accept or Discard."
                : "The enrichment changed nothing to review.", StatusKind.Info);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Enrichment cancelled.", StatusKind.Info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorVM.{Op}", "EnrichFromLayout");
            SetStatus($"Couldn't enrich the layout: {ex.Message}", StatusKind.Error);
        }
        finally
        {
            IsEnriching = false;
            _enrichCts?.Dispose();
            _enrichCts = null;
        }
    }

    [RelayCommand]
    private void CancelEnrich() => _enrichCts?.Cancel();

    /// <summary>
    /// Apply the staged enrichment: copy ONLY the new descs onto the live elements, in order. Bbox,
    /// text, palette and selection are untouched; the service's preservation gate guarantees the
    /// element lists line up index-for-index. Setting Desc fires CanvasInvalidated through the
    /// per-item change subscription.
    /// </summary>
    [RelayCommand]
    private void AcceptEnrich()
    {
        if (_enrichCandidate?.CompositionalDeconstruction.Elements is not { } enriched) return;

        var count = Math.Min(Elements.Count, enriched.Count);
        for (var i = 0; i < count; i++)
            Elements[i].Desc = enriched[i].Desc ?? string.Empty;

        ClearEnrichPreview();
        SetStatus("Applied the enriched descriptions.", StatusKind.Success);
    }

    [RelayCommand]
    private void DiscardEnrich()
    {
        ClearEnrichPreview();
        SetStatus("Discarded the enrichment.", StatusKind.Info);
    }

    private void BuildEnrichPreview(V4JsonPrompt original, V4JsonPrompt enriched)
    {
        EnrichPreview.Clear();
        var before = original.CompositionalDeconstruction.Elements;
        var after = enriched.CompositionalDeconstruction.Elements;
        var count = Math.Min(before.Count, after.Count);
        for (var i = 0; i < count; i++)
            EnrichPreview.Add(new EnrichPreviewItemViewModel(
                i, SummaryFor(before[i]), before[i].Desc ?? string.Empty, after[i].Desc ?? string.Empty));
    }

    private void ClearEnrichPreview()
    {
        _enrichCandidate = null;
        EnrichPreview.Clear();
        HasEnrichPreview = false;
    }

    private static string SummaryFor(Element element)
    {
        var body = element.Type == Element.TextType && !string.IsNullOrWhiteSpace(element.Text)
            ? $"“{element.Text}”"
            : element.Desc;
        if (string.IsNullOrWhiteSpace(body)) body = "(empty)";
        return $"[{element.Type}] {body}";
    }

    [RelayCommand]
    private async Task SaveToFileAsync()
    {
        var model = BuildModel();
        if (!ReportValidation(model)) return;

        var content = Content();
        try
        {
            var pretty = V4JsonPromptSerializer.Serialize(model, indented: true);
            ExportedPath = await _fileService.SaveAsync(model.HighLevelDescription, pretty);
            _savedContent = content;
            SetStatus($"Saved: {ExportedPath}", StatusKind.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorVM.{Op}", "SaveToFile");
            SetStatus($"Couldn't save the JSON file: {ex.Message}", StatusKind.Error);
        }
    }

    [RelayCommand]
    private void ShowExportInFolder()
    {
        try
        {
            if (string.IsNullOrEmpty(ExportedPath)) return;
            _fileLauncher.RevealInFolder(ExportedPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IdeogramStructureEditorVM.{Op}", "ShowExportInFolder");
        }
    }

    private bool ReportValidation(V4JsonPrompt model)
    {
        var errors = V4JsonPromptValidator.Validate(model);
        if (errors.Count == 0) return true;

        SetStatus(string.Join(Environment.NewLine, errors), StatusKind.Error);
        return false;
    }

    private void SetStatus(string message, StatusKind kind)
    {
        StatusMessage = message;
        StatusKind = kind;
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

using CommunityToolkit.Mvvm.ComponentModel;
using ImageGenerator.MAUI.Core.Domain.Descriptors.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Presentation.Common;
using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// The two prompt formats the editor writes. The canvas, the elements and undo are shared; reading,
/// writing, checking and the visible fields depend on <see cref="Format"/>, which follows the
/// selected model.
/// </summary>
public partial class IdeogramStructureEditorViewModel
{
    /// <summary>Set before a caption is loaded and constant afterwards.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMoss), nameof(IsIdeogram), nameof(HeaderText), nameof(DescriptionLabel),
        nameof(NewBoxTypes), nameof(ShowsResolutionPicker), nameof(CanvasNote), nameof(JsonPreview))]
    private LayoutFormat _format;

    public bool IsMoss => Format == LayoutFormat.Moss;
    public bool IsIdeogram => !IsMoss;

    public string HeaderText => IsMoss
        ? "Build a MOSS-Image layout visually. Apply writes it into the prompt box; Save exports it with pixel boxes for the current size."
        : "Build Ideogram V4's json_prompt visually. Apply writes it into the prompt box; Save exports a portable .json file.";

    public string DescriptionLabel => IsMoss
        ? "Caption: the whole image, its style and background (required)"
        : "High-level description (required, 1–2 sentences)";

    /// <summary>MOSS only: medium and genre, comma-separated.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _styleTags = string.Empty;

    private const string NoCanvasType = "not set";

    public IReadOnlyList<string> CanvasTypes { get; } = (string[])[NoCanvasType, .. MossLayout.CanvasTypes];

    /// <summary>MOSS only: whether the image is one picture or several.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(JsonPreview))]
    private string _canvasType = NoCanvasType;

    private void AdoptModelFormat()
    {
        Format = _generator?.PromptFormat ?? LayoutFormat.Ideogram;
        UpdateCanvasRequest();
    }

    /// <summary>The size in pixels a MOSS workflow renders next; null when unknown or for Ideogram.</summary>
    private (int Width, int Height)? OutputSize =>
        IsMoss && _generator is { } generator
            ? generator.ComfyUi.MossSlot?.Size?.Resolve(
                IsAspectRatioMode ? SelectedResolution : null,
                FallbackComfyUiDescriptor.ParseMegapixels(generator.Parameters.Resolution))
            : null;

    /// <summary>A workflow with a fixed size ignores the picker.</summary>
    public bool ShowsResolutionPicker => !IsMoss || _generator?.ComfyUi.MossSlot?.Size is not { Width: not null };

    private string Serialize(bool indented = false) => IsMoss
        ? MossLayoutSerializer.Serialize(BuildMossLayout(), indented)
        : V4JsonPromptSerializer.Serialize(BuildModel(), indented);

    private IReadOnlyList<string> Validate() => IsMoss
        ? MossLayoutValidator.Validate(BuildMossLayout())
        : V4JsonPromptValidator.Validate(BuildModel());

    internal MossLayout BuildMossLayout() => new()
    {
        Caption = HighLevelDescription.Trim(),
        Meta = [.. LayoutConversion.SplitTags(StyleTags)],
        Canvas = MossLayout.CanvasTypes.Contains(CanvasType) ? CanvasType : null,
        Palette = ElementItemViewModel.ParsePalette(StylePaletteText) ?? [],
        Items = [.. Elements.Select(e => e.ToMossItem())]
    };

    /// <summary>
    /// Loads a caption for the selected model. One in the other format is converted if the user agrees;
    /// the prompt box keeps its content until Apply.
    /// </summary>
    /// <returns>False when the user does not want the conversion, so there is nothing to edit.</returns>
    public async Task<bool> LoadAsync(string? json)
    {
        if (_generator is not null) await _generator.ComfyUi.MossProbe;
        AdoptModelFormat();
        MarkSaved();

        if (LayoutFormats.Detect(json) is not { } found || found == Format || PrepareConversion(json!) is not { } conversion)
        {
            LoadFromJson(json);
            return true;
        }

        var (from, to) = (LayoutFormats.NameOf(found), LayoutFormats.NameOf(Format));
        var message = "The selected model reads " + to + " JSON. Elements, texts, boxes and palettes are taken over.\n\n"
                      + string.Join("\n", conversion.Notes.Select(n => "• " + n))
                      + "\n\nThe prompt box stays as it is until you click Apply.";
        if (!await ConfirmAsync($"Convert this {from} prompt to {to}?", message, "Convert", "Cancel"))
        {
            if (_generator is not null) _generator.Navigation.PendingEditorPicture = null;
            return false;
        }

        conversion.Show();
        SelectedElement = Elements.FirstOrDefault();
        _whyApplyAsks = null;
        SetStatus($"Converted from {from} to {to}. Check the fields, then Apply.", StatusKind.Info);
        MarkSaved();
        StartHistory();
        return true;
    }

    /// <summary>Null when the source cannot be read; loading it then reports why.</summary>
    private (IReadOnlyList<string> Notes, Action Show)? PrepareConversion(string json)
    {
        const string unknownFields = "Fields this editor does not know: dropped.";
        try
        {
            if (IsMoss)
            {
                var caption = V4JsonPromptSerializer.Deserialize(json);
                var (layout, notes) = LayoutConversion.ToMoss(caption);
                return (V4JsonPromptSerializer.HoldsAllOf(json, caption) ? notes : [.. notes, unknownFields],
                    () => Show(layout));
            }

            var size = PixelBoxSize;
            var hasPixelBoxes = MossLayoutSerializer.HasPixelBoxes(json);
            var grid = MossLayoutSerializer.ToGrid(json, size, out var complete);
            var source = MossLayoutSerializer.Deserialize(grid);
            var (converted, mossNotes) = LayoutConversion.ToIdeogram(source);
            List<string> all = [.. mossNotes];
            if (hasPixelBoxes)
                all.Add(size is not { } s
                    ? "Boxes: left out. They are in pixels, and the image size they were written for is unknown."
                    : $"Boxes: read as pixels of a {s.Width} × {s.Height} image"
                      + (complete ? "." : "; some lie outside it and are cut."));
            if (!MossLayoutSerializer.HoldsAllOf(grid, source)) all.Add(unknownFields);
            return (all, () => Show(converted));
        }
        catch (Exception ex) when (ex is V4JsonPromptParseException or MossLayoutException)
        {
            _logger.LogInformation(ex, "IdeogramStructureEditorVM.{Op}: caption not readable", "PrepareConversion");
            return null;
        }
    }

    // MOSS's own boxes only make sense with the size of the image they were written for: the
    // picture's, or else what the selected MOSS workflow renders.
    private (int Width, int Height)? PixelBoxSize =>
        (_generator?.Navigation.PendingEditorPicture ?? Picture) is { } picture
            ? (picture.Width, picture.Height)
            : OutputSize;

    private void LoadMossLayout(string json)
    {
        try
        {
            if (!MossLayoutSerializer.IsLayout(json)) throw new MossLayoutException("This is not a MOSS layout.");

            var grid = MossLayoutSerializer.ToGrid(json, PixelBoxSize, out var complete);
            Show(MossLayoutSerializer.Deserialize(grid));
            SelectedElement = Elements.FirstOrDefault();
            _whyApplyAsks = complete && MossLayoutSerializer.HoldsAllOf(grid, BuildMossLayout()) ? null : NotFullyLoaded;
            if (!complete)
                SetStatus("Some boxes do not fit the image size and were cut or left out. "
                          + "Apply asks before it replaces the prompt.", StatusKind.Warning);
            else if (_whyApplyAsks is null && MossLayoutSerializer.HasPixelBoxes(json) && PixelBoxSize is { } size)
                SetStatus($"Loaded {Elements.Count} element(s). Their boxes were read as pixels of a "
                          + $"{size.Width} × {size.Height} image.", StatusKind.Info);
            else ReportLoaded();
        }
        catch (MossLayoutException ex)
        {
            _whyApplyAsks = NotFullyLoaded;
            _logger.LogInformation(ex, "IdeogramStructureEditorVM.{Op}: prompt not loadable, starting fresh", "LoadMossLayout");
            SetStatus(ex.Message + " Starting fresh; Apply asks before it replaces it.", StatusKind.Warning);
        }
    }

    private void ReportLoaded()
    {
        if (_whyApplyAsks is not null)
            SetStatus($"Loaded {Elements.Count} element(s), but the prompt holds content this editor cannot keep. "
                      + "Apply asks before it replaces it.", StatusKind.Warning);
        else
            SetStatus($"Loaded structured prompt with {Elements.Count} element(s).", StatusKind.Info);
    }

    private void Show(MossLayout layout)
    {
        HighLevelDescription = layout.Caption;
        StyleTags = string.Join(", ", layout.Meta);
        CanvasType = layout.Canvas ?? NoCanvasType;
        StylePaletteText = string.Join(", ", layout.Palette);
        foreach (var item in layout.Items) Elements.Add(ElementItemViewModel.FromMossItem(item));
    }

    private void Show(V4JsonPrompt model)
    {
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
    }
}

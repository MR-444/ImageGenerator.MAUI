using CommunityToolkit.Mvvm.ComponentModel;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Presentation.Common;
// MAUI's implicit usings bring in Microsoft.Maui.Controls.Element — disambiguate.
using Element = ImageGenerator.MAUI.Core.Domain.Ideogram.Element;

namespace ImageGenerator.MAUI.Presentation.ViewModels;

/// <summary>
/// Editable surface for one structured-prompt element. The type (obj/text) is fixed at
/// creation — the editor offers separate "Add object"/"Add text" actions instead of retyping
/// in place, which keeps the text-only fields unambiguous. Bbox values clamp themselves onto
/// the 0–1000 grid so sliders and numeric entries can bind directly.
/// </summary>
public partial class ElementItemViewModel : ObservableObject
{
    public ElementItemViewModel(string type)
    {
        _type = type;
    }

    /// <summary>MOSS only: a person, which MOSS labels differently from an object.</summary>
    public const string CharacterType = MossItem.CharacterLabel;

    /// <summary>obj, text, or for MOSS also character and any other label a layout came with.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsText), nameof(IsCharacter), nameof(Summary))]
    private string _type;

    public bool IsCharacter
    {
        get => Type == CharacterType;
        set
        {
            if (!IsText && value != IsCharacter) Type = value ? CharacterType : Element.ObjType;
        }
    }

    /// <summary>MOSS only: comma-separated tags.</summary>
    [ObservableProperty]
    private string _tagsText = string.Empty;

    public bool IsText => Type == Element.TextType;

    /// <summary>Drives the row highlight. Set by the editor when its selected element changes.</summary>
    [ObservableProperty]
    private bool _isSelected;

    private string _desc = string.Empty;

    public string Desc
    {
        get => _desc;
        set
        {
            if (SetProperty(ref _desc, LineBreaks.Normalize(value))) OnPropertyChanged(nameof(Summary));
        }
    }

    private string _text = string.Empty;

    public string Text
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, LineBreaks.Normalize(value))) OnPropertyChanged(nameof(Summary));
        }
    }

    [ObservableProperty]
    private bool _hasBbox;

    [ObservableProperty]
    private int _yMin = 250;

    [ObservableProperty]
    private int _xMin = 250;

    [ObservableProperty]
    private int _yMax = 750;

    [ObservableProperty]
    private int _xMax = 750;

    /// <summary>Comma/space-separated #RRGGBB values; normalized by <see cref="ParsePalette"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Swatches))]
    private string _paletteText = string.Empty;

    // Hex is case-insensitive to ParsePalette but the schema (and the chips) use uppercase;
    // normalizing here lets the Entry's OneWay binding rewrite typed lowercase live. The
    // re-entrant set stops at the [ObservableProperty] equality check.
    partial void OnPaletteTextChanged(string value)
    {
        var normalized = value.ToUpperInvariant();
        if (normalized != value) PaletteText = normalized;
    }

    /// <summary>Renderable chips for the current palette text (unparseable entries skipped).</summary>
    public IReadOnlyList<PaletteSwatch> Swatches => PaletteSwatches.From(PaletteText);

    /// <summary>One-line caption for the elements master list and the canvas label.</summary>
    public string Summary
    {
        get
        {
            var body = IsText
                ? string.IsNullOrWhiteSpace(Text) ? Desc : $"“{Text}”"
                : Desc;
            if (string.IsNullOrWhiteSpace(body)) body = "(empty)";
            return $"[{Type}] {body}";
        }
    }

    partial void OnYMinChanged(int value) => ClampIntoGrid(value, v => YMin = v);
    partial void OnXMinChanged(int value) => ClampIntoGrid(value, v => XMin = v);
    partial void OnYMaxChanged(int value) => ClampIntoGrid(value, v => YMax = v);
    partial void OnXMaxChanged(int value) => ClampIntoGrid(value, v => XMax = v);

    private static void ClampIntoGrid(int value, Action<int> assign)
    {
        var clamped = Math.Clamp(value, 0, V4JsonPrompt.CanvasSize);
        if (clamped != value) assign(clamped);
    }

    public Element ToElement() => new()
    {
        Type = Type,
        Desc = NullIfBlank(Desc),
        Text = IsText ? NullIfBlank(Text) : null,
        Bbox = HasBbox ? V4JsonPromptValidator.ClampBbox([YMin, XMin, YMax, XMax]) : null,
        ColorPalette = ParsePalette(PaletteText)
    };

    public static ElementItemViewModel FromElement(Element element)
    {
        var item = new ElementItemViewModel(element.Type)
        {
            Desc = element.Desc ?? string.Empty,
            Text = element.Text ?? string.Empty,
            PaletteText = element.ColorPalette is { Count: > 0 } ? string.Join(", ", element.ColorPalette) : string.Empty
        };
        item.Place(element.Bbox);
        return item;
    }

    public MossItem ToMossItem() => new()
    {
        Label = Type == Element.ObjType ? MossItem.ObjectLabel : Type,
        Caption = Desc.Trim(),
        Text = IsText ? NullIfBlank(Text) : null,
        Bbox = HasBbox ? V4JsonPromptValidator.ClampBbox([YMin, XMin, YMax, XMax]) : null,
        Tags = [.. LayoutConversion.SplitTags(TagsText)],
        Palette = ParsePalette(PaletteText) ?? []
    };

    public static ElementItemViewModel FromMossItem(MossItem source)
    {
        var item = new ElementItemViewModel(source.Label == MossItem.ObjectLabel ? Element.ObjType : source.Label)
        {
            Desc = source.Caption,
            Text = source.Text ?? string.Empty,
            TagsText = string.Join(", ", source.Tags),
            PaletteText = string.Join(", ", source.Palette)
        };
        item.Place(source.Bbox);
        return item;
    }

    private void Place(int[]? bbox)
    {
        if (bbox is not { Length: 4 }) return;
        HasBbox = true;
        (YMin, XMin, YMax, XMax) = (bbox[0], bbox[1], bbox[2], bbox[3]);
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Splits on commas/semicolons/whitespace, uppercases, and prefixes a missing '#' on
    /// 6-char entries. Anything still malformed is kept as-is so the validator can name it.
    /// </summary>
    public static List<string>? ParsePalette(string paletteText)
    {
        if (string.IsNullOrWhiteSpace(paletteText)) return null;

        var colors = paletteText
            .Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToUpperInvariant())
            .Select(c => c.Length == 6 && !c.StartsWith('#') ? "#" + c : c)
            .ToList();
        return colors.Count > 0 ? colors : null;
    }
}

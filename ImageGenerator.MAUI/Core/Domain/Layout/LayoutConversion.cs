using ImageGenerator.MAUI.Core.Domain.Ideogram;
// MAUI's implicit usings bring in Microsoft.Maui.Controls.Element — disambiguate.
using Element = ImageGenerator.MAUI.Core.Domain.Ideogram.Element;

namespace ImageGenerator.MAUI.Core.Domain.Layout;

/// <summary>
/// Turns one structured prompt format into the other. The notes say, for the question before the
/// conversion, what is merged, left out or still to be filled in.
/// </summary>
public static class LayoutConversion
{
    public static (MossLayout Layout, IReadOnlyList<string> Notes) ToMoss(V4JsonPrompt source)
    {
        var notes = new List<string>();
        var style = source.StyleDescription;
        var composition = source.CompositionalDeconstruction;

        (string Name, string? Value)[] merged =
        [
            ("Background", composition.Background),
            ("Style", string.IsNullOrWhiteSpace(style?.Photo) ? style?.ArtStyle : style.Photo),
            ("Aesthetics", style?.Aesthetics),
            ("Lighting", style?.Lighting)
        ];
        merged = [.. merged.Where(m => !string.IsNullOrWhiteSpace(m.Value))];
        if (merged.Length > 0)
            notes.Add($"{string.Join(", ", merged.Select(m => m.Name))}: merged into the caption.");
        if (!string.IsNullOrWhiteSpace(style?.Medium)) notes.Add("Medium: becomes a style tag.");

        var unplaced = composition.Elements.Count(e => e.Bbox is null);
        if (unplaced > 0) notes.Add($"{unplaced} element(s) without a box: MOSS needs one for each, so place them before Apply.");

        return (new MossLayout
        {
            Caption = string.Join(' ', (string[])
            [
                .. Sentence(source.HighLevelDescription),
                .. merged.SelectMany(m => Sentence($"{m.Name}: {m.Value!.Trim()}"))
            ]),
            Meta = [.. SplitTags(style?.Medium)],
            Palette = [.. style?.ColorPalette ?? []],
            Items =
            [
                .. composition.Elements.Select(e => new MossItem
                {
                    Label = e.Type == Element.TextType ? MossItem.TextLabel : MossItem.ObjectLabel,
                    Caption = e.Desc ?? string.Empty,
                    Text = e.Type == Element.TextType ? e.Text : null,
                    Bbox = e.Bbox is { Length: 4 } box ? [.. box] : null,
                    Palette = [.. e.ColorPalette ?? []]
                })
            ]
        }, notes);
    }

    public static (V4JsonPrompt Caption, IReadOnlyList<string> Notes) ToIdeogram(MossLayout source)
    {
        var notes = new List<string>();
        var tags = source.Meta.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        StyleDescription? style = null;
        if (tags.Count > 0 || source.Palette.Count > 0)
        {
            // Ideogram wants a medium and a style phrase. The first tag is the medium, the others describe it.
            var medium = tags.FirstOrDefault();
            var phrase = tags.Count > 1 ? string.Join(", ", tags.Skip(1)) : medium;
            var isPhoto = tags.Any(t => t.Contains("photo", StringComparison.OrdinalIgnoreCase));
            style = new StyleDescription
            {
                Medium = medium,
                Photo = isPhoto ? phrase : null,
                ArtStyle = isPhoto ? null : phrase,
                ColorPalette = Limit(source.Palette, StyleDescription.MaxPaletteColors)
            };
            notes.Add(medium is null
                ? "The palette needs a style description, so fill in medium and art style before Apply."
                : "Style tags: become medium and " + (isPhoto ? "photo style." : "art style."));
        }

        if (source.Canvas is not null) notes.Add($"Canvas type \"{source.Canvas}\": dropped.");
        if (source.Items.Any(i => i.Label is not (MossItem.ObjectLabel or MossItem.TextLabel)))
            notes.Add("Characters and other labels: become plain objects.");
        if (source.Items.Any(i => i.Tags.Count > 0)) notes.Add("Element tags: added to the element descriptions.");
        if (source.Palette.Count > StyleDescription.MaxPaletteColors
            || source.Items.Any(i => i.Palette.Count > Element.MaxPaletteColors))
            notes.Add($"Palettes: cut to {StyleDescription.MaxPaletteColors} colors for the image and "
                      + $"{Element.MaxPaletteColors} per element.");
        notes.Add("Background: Ideogram requires one, so fill it in before Apply.");

        return (new V4JsonPrompt
        {
            HighLevelDescription = source.Caption,
            StyleDescription = style,
            CompositionalDeconstruction = new CompositionalDeconstruction
            {
                Elements =
                [
                    .. source.Items.Select(i =>
                    {
                        var isText = i.Label == MossItem.TextLabel;
                        return new Element
                        {
                            Type = isText ? Element.TextType : Element.ObjType,
                            Desc = i.Tags.Count > 0 ? $"{i.Caption} ({string.Join(", ", i.Tags)})".Trim() : i.Caption,
                            Text = isText ? i.Text : null,
                            Bbox = i.Bbox is { Length: 4 } box ? [.. box] : null,
                            ColorPalette = Limit(i.Palette, Element.MaxPaletteColors)
                        };
                    })
                ]
            }
        }, notes);
    }

    /// <summary>Comma-separated tags as a list.</summary>
    public static IEnumerable<string> SplitTags(string? text) =>
        (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static List<string>? Limit(List<string> palette, int max) =>
        palette.Count == 0 ? null : [.. palette.Take(max)];

    private static IEnumerable<string> Sentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        text = text.Trim();
        yield return char.IsPunctuation(text[^1]) ? text : text + ".";
    }
}

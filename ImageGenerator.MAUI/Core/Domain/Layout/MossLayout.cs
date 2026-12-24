using System.Text.RegularExpressions;

namespace ImageGenerator.MAUI.Core.Domain.Layout;

/// <summary>
/// MOSS-Image's layout prompt: a <c>summary</c> of the whole image and one entry per placed item.
/// Boxes are [y_min, x_min, y_max, x_max] on the editor's 0–1000 grid. MOSS itself wants pixels
/// from the image centre; <see cref="MossLayoutSerializer.ToPixels"/> writes those once the output
/// size is known.
/// </summary>
public sealed class MossLayout
{
    /// <summary>The values MOSS documents for <c>summary.canvas</c>.</summary>
    public static readonly IReadOnlyList<string> CanvasTypes = ["single", "multi_panel", "collage"];

    public string Caption { get; set; } = string.Empty;
    /// <summary>Medium and genre tags, e.g. "photograph".</summary>
    public List<string> Meta { get; set; } = [];
    public string? Canvas { get; set; }
    public List<string> Palette { get; set; } = [];
    public List<MossItem> Items { get; set; } = [];
}

public sealed class MossItem
{
    public const string ObjectLabel = "object";
    public const string TextLabel = "text";
    public const string CharacterLabel = "character";

    /// <summary>Object, character or text; other labels are kept as they are.</summary>
    public string Label { get; set; } = ObjectLabel;
    public string Caption { get; set; } = string.Empty;
    public string? Text { get; set; }
    /// <summary>Null = unplaced, which MOSS does not accept.</summary>
    public int[]? Bbox { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> Palette { get; set; } = [];
}

/// <summary>The rules of MOSS's own layout compiler, as messages for the editor's status line.</summary>
public static partial class MossLayoutValidator
{
    [GeneratedRegex("^#[0-9A-F]{6}$")]
    private static partial Regex HexColorRegex();

    public static IReadOnlyList<string> Validate(MossLayout layout)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(layout.Caption)) errors.Add("Caption is required.");
        if (layout.Canvas is { } canvas && !MossLayout.CanvasTypes.Contains(canvas))
            errors.Add($"Canvas must be one of: {string.Join(", ", MossLayout.CanvasTypes)}.");
        CheckPalette(layout.Palette, "Image palette", errors);

        if (layout.Items.Count == 0)
            errors.Add("Add at least one element. Without any, MOSS takes a plain text prompt.");

        for (var i = 0; i < layout.Items.Count; i++)
        {
            var item = layout.Items[i];
            var label = $"Element {i + 1} ({item.Label})";
            if (string.IsNullOrWhiteSpace(item.Caption)) errors.Add($"{label}: description is required.");
            if (item.Label == MossItem.TextLabel && string.IsNullOrWhiteSpace(item.Text))
                errors.Add($"{label}: text content is required.");
            if (item.Bbox is not { Length: 4 } box)
                errors.Add($"{label}: MOSS needs a bounding box for every element.");
            else if (box[0] >= box[2] || box[1] >= box[3])
                errors.Add($"{label}: the bounding box has no area.");
            CheckPalette(item.Palette, $"{label} palette", errors);
        }
        return errors;
    }

    private static void CheckPalette(List<string> palette, string label, List<string> errors) =>
        errors.AddRange(palette.Where(c => !HexColorRegex().IsMatch(c))
            .Select(c => $"{label}: '{c}' is not an uppercase #RRGGBB hex color."));
}

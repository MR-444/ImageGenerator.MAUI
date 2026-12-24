using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImageGenerator.MAUI.Core.Domain.Ideogram;

namespace ImageGenerator.MAUI.Core.Domain.Layout;

/// <summary>Thrown when a MOSS layout cannot be read or converted. The message is for the user.</summary>
public sealed class MossLayoutException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads and writes MOSS layouts. In the prompt box the boxes stay on the 0–1000 grid
/// (<see cref="GridSpace"/>, a name MOSS itself does not know), so they still fit after the aspect
/// ratio or the megapixels change. <see cref="ToPixels"/> turns them into MOSS's own coordinates
/// when the job is sent.
/// </summary>
public static class MossLayoutSerializer
{
    public const string GridSpace = "relative_1000";
    public const string PixelSpace = "abs_centralized";

    private const string SpaceKey = "bbox_coord_space";
    private const string FormatKey = "bbox_format";
    private const string BoxOrder = "yxyx";

    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };

    /// <summary>True for a JSON object with MOSS's <c>items</c> list and its summary or box format.</summary>
    public static bool IsLayout(string? json) =>
        TryRoot(json) is { } root
        && root["items"] is JsonArray
        && (root["summary"] is JsonObject || root.ContainsKey(SpaceKey));

    /// <summary>The description of the whole image, without the items.</summary>
    public static string CaptionOf(string json) => Text(Root(json)["summary"]?["caption"]) ?? string.Empty;

    /// <summary>True when the boxes are in MOSS's own pixels, so the layout only fits one image size.</summary>
    public static bool HasPixelBoxes(string json) => SpaceOf(Root(json)) == PixelSpace;

    /// <summary>
    /// The layout as MOSS reads it, for an image of this size. A layout that already has pixel boxes
    /// comes back unchanged.
    /// </summary>
    /// <param name="size">Null when unknown, which only a layout with pixel boxes can do without.</param>
    public static string ToPixels(string json, (int Width, int Height)? size, bool indented = false)
    {
        var root = Root(json);
        if (SpaceOf(root) == PixelSpace) return json;
        if (size is not { } s)
            throw new MossLayoutException(
                "The output size of this workflow could not be determined, and MOSS needs its boxes in pixels. "
                + "Use an empty latent whose width and height are numbers or come from a ResolutionSelector.");

        // The same rounding as ComfyUI's MOSSImageLayoutPrompt: whole pixels that enclose the box.
        ReplaceBoxes(root, box =>
        [
            Down(box[0], s.Height) - s.Height / 2, Down(box[1], s.Width) - s.Width / 2,
            Up(box[2], s.Height) - s.Height / 2, Up(box[3], s.Width) - s.Width / 2
        ]);
        root[SpaceKey] = PixelSpace;
        root[FormatKey] = BoxOrder;
        return root.ToJsonString(indented ? Indented : Compact);

        static int Down(double grid, int side) => (int)Math.Floor(Math.Round(grid * side / V4JsonPrompt.CanvasSize, 9));
        static int Up(double grid, int side) => (int)Math.Ceiling(Math.Round(grid * side / V4JsonPrompt.CanvasSize, 9));
    }

    /// <summary>The layout with its boxes on the 0–1000 grid.</summary>
    /// <param name="size">
    /// The image size the pixel boxes were written for. When it is unknown, pixel boxes are left out.
    /// </param>
    /// <param name="complete">False when a box was left out or did not fit into an image of this size.</param>
    public static string ToGrid(string json, (int Width, int Height)? size, out bool complete)
    {
        var root = Root(json);
        complete = true;
        if (SpaceOf(root) == GridSpace) return json;

        var fits = true;
        if (size is { } s)
            ReplaceBoxes(root, box =>
            [
                Grid(box[0], s.Height), Grid(box[1], s.Width), Grid(box[2], s.Height), Grid(box[3], s.Width)
            ]);
        else
            foreach (var item in Items(root))
                if (item.Remove("bbox")) fits = false;

        root[SpaceKey] = GridSpace;
        root[FormatKey] = BoxOrder;
        complete = fits;
        return root.ToJsonString(Compact);

        int Grid(double pixel, int side)
        {
            var grid = (int)Math.Round((pixel + side / 2) * V4JsonPrompt.CanvasSize / side);
            if (grid is < 0 or > V4JsonPrompt.CanvasSize) fits = false;
            return Math.Clamp(grid, 0, V4JsonPrompt.CanvasSize);
        }
    }

    /// <summary>Reads a layout whose boxes are on the grid; see <see cref="ToGrid"/>.</summary>
    public static MossLayout Deserialize(string json)
    {
        var root = Root(json);
        if (SpaceOf(root) != GridSpace) throw new MossLayoutException("The boxes are not on the 0–1000 grid.");

        var summary = root["summary"] as JsonObject;
        return new MossLayout
        {
            Caption = Text(summary?["caption"]) ?? string.Empty,
            Meta = Texts(summary?["meta"]),
            Canvas = Text(summary?["canvas"]) is { Length: > 0 } canvas ? canvas : null,
            Palette = Texts(summary?["palette"]),
            Items =
            [
                .. Items(root).Select(item => new MossItem
                {
                    Label = Text(item["label"]) is { Length: > 0 } label ? label : MossItem.ObjectLabel,
                    Caption = Text(item["caption"]) ?? string.Empty,
                    Text = Text(item["text"]),
                    Bbox = item["bbox"] is { } box ? [.. BoxOf(box).Select(v => (int)Math.Round(v))] : null,
                    Tags = Texts(item["tags"]),
                    Palette = Texts(item["palette"])
                })
            ]
        };
    }

    public static string Serialize(MossLayout layout, bool indented = false)
    {
        var summary = new JsonObject();
        AddTexts(summary, "meta", layout.Meta);
        if (layout.Canvas is not null) summary["canvas"] = layout.Canvas;
        summary["caption"] = layout.Caption;
        AddTexts(summary, "palette", layout.Palette);

        var items = new JsonArray();
        foreach (var item in layout.Items)
        {
            var node = new JsonObject { ["label"] = item.Label, ["caption"] = item.Caption };
            if (item.Text is not null) node["text"] = item.Text;
            AddTexts(node, "tags", item.Tags);
            AddTexts(node, "palette", item.Palette);
            if (item.Bbox is not null) node["bbox"] = new JsonArray([.. item.Bbox.Select(v => (JsonNode)v)]);
            items.Add((JsonNode)node);
        }

        return new JsonObject
        {
            ["summary"] = summary, ["items"] = items, [SpaceKey] = GridSpace, [FormatKey] = BoxOrder
        }.ToJsonString(indented ? Indented : Compact);
    }

    /// <summary>True when <paramref name="layout"/> still holds everything written in the grid layout.</summary>
    public static bool HoldsAllOf(string gridJson, MossLayout layout) =>
        V4JsonPromptSerializer.Holds(Root(gridJson), Root(Serialize(layout)));

    private static JsonObject? TryRoot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{')) return null;
        try
        {
            // A key that appears twice would otherwise only throw when its object is first read.
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject Root(string json) =>
        TryRoot(json) ?? throw new MossLayoutException("This is not a valid MOSS layout.");

    // Without a name the boxes are MOSS's own: nothing else writes layouts without one.
    private static string SpaceOf(JsonObject root)
    {
        var space = Text(root[SpaceKey]) ?? PixelSpace;
        if (space is not (GridSpace or PixelSpace))
            throw new MossLayoutException(
                $"This MOSS layout uses {SpaceKey} \"{space}\". Only \"{PixelSpace}\" and \"{GridSpace}\" are supported.");
        if (Text(root[FormatKey]) is { } order && order != BoxOrder)
            throw new MossLayoutException($"This MOSS layout uses {FormatKey} \"{order}\". Only \"{BoxOrder}\" is supported.");
        return space;
    }

    private static IEnumerable<JsonObject> Items(JsonObject root) =>
        (root["items"] as JsonArray ?? []).OfType<JsonObject>();

    private static void ReplaceBoxes(JsonObject root, Func<double[], int[]> convert)
    {
        foreach (var item in Items(root))
            if (item["bbox"] is { } box)
                item["bbox"] = new JsonArray([.. convert(BoxOf(box)).Select(v => (JsonNode)v)]);
    }

    private static double[] BoxOf(JsonNode node) =>
        node is JsonArray { Count: 4 } array && array.All(v => v?.GetValueKind() == JsonValueKind.Number)
            ? [.. array.Select(v => v!.GetValue<double>())]
            : throw new MossLayoutException("A bbox in this MOSS layout does not have four numbers.");

    private static string? Text(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static List<string> Texts(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(Text).OfType<string>()] : [];

    private static void AddTexts(JsonObject target, string key, List<string> values)
    {
        if (values.Count > 0) target[key] = new JsonArray([.. values.Select(v => (JsonNode)v)]);
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ImageGenerator.MAUI.Core.Domain.Ideogram;

/// <summary>Thrown when a string cannot be parsed as a structured V4 prompt.</summary>
public sealed class V4JsonPromptParseException : Exception
{
    public V4JsonPromptParseException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Single serialization authority for <see cref="V4JsonPrompt"/>. Compact output (the default)
/// must byte-match Python's <c>json.dumps(separators=(",",":"))</c> — System.Text.Json with
/// <c>WriteIndented=false</c> already emits no whitespace, and a unit test pins the exact
/// string so nobody hand-rolls a minifier later. Indented output is for the on-disk export.
/// </summary>
public static class V4JsonPromptSerializer
{
    // UnsafeRelaxedJsonEscaping keeps non-ASCII (umlauts) and quotes-only escaping in the
    // exported file readable; the payload stays valid JSON either way because json_prompt is
    // re-escaped as a plain string value when the outer Replicate payload is serialized.
    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new ElementJsonConverter() }
    };

    private static readonly JsonSerializerOptions Indented = new(Compact)
    {
        WriteIndented = true
    };

    public static string Serialize(V4JsonPrompt model, bool indented = false) =>
        JsonSerializer.Serialize(model, indented ? Indented : Compact);

    /// <summary>
    /// True when the text is a JSON object with at least one top-level field of this caption.
    /// <see cref="Deserialize"/> skips fields it does not know, so other JSON (an edit's
    /// <c>instruction_caption</c>, another model's layout) comes back as an empty caption.
    /// </summary>
    public static bool IsGenerationCaption(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && (doc.RootElement.TryGetProperty("high_level_description", out _)
                       || doc.RootElement.TryGetProperty("style_description", out _)
                       || doc.RootElement.TryGetProperty("compositional_deconstruction", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="model"/> still holds everything written in <paramref name="json"/>.
    /// False when a field was skipped, dropped or changed on the way in. Empty values, surrounding
    /// blanks and the spelling of hex colours do not count.
    /// </summary>
    public static bool HoldsAllOf(string json, V4JsonPrompt model)
    {
        try
        {
            return Holds(JsonNode.Parse(json), JsonNode.Parse(Serialize(model)));
        }
        // ArgumentException: a key that appears twice in one object.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Compares any two JSON trees by the rules of <see cref="HoldsAllOf"/>.</summary>
    internal static bool Holds(JsonNode? source, JsonNode? kept) => source switch
    {
        null => true,
        JsonObject obj => obj.All(p => Holds(p.Value, (kept as JsonObject)?[p.Key])),
        JsonArray array => HoldsItems([.. array.Where(item => item is not null)], kept as JsonArray),
        _ => string.Equals(Plain(source), Plain(kept), StringComparison.OrdinalIgnoreCase)
    };

    private static bool HoldsItems(JsonNode?[] source, JsonArray? kept) =>
        source.Length == (kept?.Count ?? 0)
        && (kept is null || source.Zip(kept).All(pair => Holds(pair.First, pair.Second)));

    private static string Plain(JsonNode? node) => (node?.ToString() ?? string.Empty).Trim().TrimStart('#');

    /// <summary>
    /// Reads a caption. A field that is <c>null</c> counts as empty, so callers never see a null
    /// string, composition or element list.
    /// </summary>
    public static V4JsonPrompt Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new V4JsonPromptParseException("Input is empty.");

        try
        {
            var model = JsonSerializer.Deserialize<V4JsonPrompt>(json, Compact)
                        ?? throw new V4JsonPromptParseException("Input deserialized to null (JSON 'null').");
            model.HighLevelDescription ??= string.Empty;
            model.CompositionalDeconstruction ??= new CompositionalDeconstruction();
            model.CompositionalDeconstruction.Background ??= string.Empty;
            model.CompositionalDeconstruction.Elements ??= [];
            model.CompositionalDeconstruction.Elements.RemoveAll(e => e is null);
            return model;
        }
        catch (JsonException ex)
        {
            throw new V4JsonPromptParseException($"Not a valid structured prompt: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Writes elements with schema-exact key order (type, bbox, text, desc, color_palette),
    /// omits keys that don't apply (obj never gets <c>text</c>, empty palettes vanish), and
    /// reads leniently — unknown keys are skipped so hand-authored JSON round-trips.
    /// </summary>
    private sealed class ElementJsonConverter : JsonConverter<Element>
    {
        public override void Write(Utf8JsonWriter writer, Element value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("type", value.Type);

            if (value.Bbox is not null)
            {
                writer.WriteStartArray("bbox");
                foreach (var coordinate in value.Bbox) writer.WriteNumberValue(coordinate);
                writer.WriteEndArray();
            }

            if (value is { Type: Element.TextType, Text: not null })
                writer.WriteString("text", value.Text);

            if (value.Desc is not null)
                writer.WriteString("desc", value.Desc);

            if (value.ColorPalette is { Count: > 0 })
            {
                writer.WriteStartArray("color_palette");
                foreach (var color in value.ColorPalette) writer.WriteStringValue(color);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        public override Element Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException("Element must be a JSON object.");

            var element = new Element { Type = string.Empty };

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var propertyName = reader.GetString();
                reader.Read();
                switch (propertyName)
                {
                    case "type":
                        element.Type = reader.GetString() ?? string.Empty;
                        break;
                    case "bbox":
                        element.Bbox = JsonSerializer.Deserialize<int[]>(ref reader, options);
                        break;
                    case "text":
                        element.Text = reader.GetString();
                        break;
                    case "desc":
                        element.Desc = reader.GetString();
                        break;
                    case "color_palette":
                        element.ColorPalette = JsonSerializer.Deserialize<List<string>>(ref reader, options);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (element.Type is not (Element.ObjType or Element.TextType))
                throw new JsonException($"Element type must be '{Element.ObjType}' or '{Element.TextType}', got '{element.Type}'.");

            return element;
        }
    }
}

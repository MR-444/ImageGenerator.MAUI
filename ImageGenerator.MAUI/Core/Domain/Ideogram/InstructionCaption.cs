using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ImageGenerator.MAUI.Core.Domain.Ideogram;

/// <summary>
/// The prompt format Ideogram's image model reads for an edit: one top-level
/// <c>instruction_caption</c> object with five fields in a fixed order, a sentence for the whole
/// edit and four lists of <c>{"type", "desc"}</c> entries saying what changes and what stays.
///
/// <see cref="FromModelReply"/> does what Ideogram's own pipeline does with its magic-prompt
/// reply: drop <c>target_canvas</c> (the output size comes from the input image, not from the
/// model's guess), put the keys in the expected order, drop keys outside the schema, and check the
/// result with the same rules as Ideogram's <c>CaptionVerifier</c>.
/// </summary>
public static class InstructionCaption
{
    public const string RootKey = "instruction_caption";

    public static readonly IReadOnlyList<string> KeyOrder =
    [
        "high_level_instruction",
        "content_change_instructions",
        "content_that_stay_the_same",
        "style_change_instructions",
        "style_that_stay_the_same"
    ];

    public static readonly IReadOnlyList<string> EntryKeyOrder = ["type", "desc"];

    // Literal UTF-8 rather than \uXXXX escapes: the verifier warns about an all-escaped caption,
    // and the user reads this text in the prompt box.
    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Turns a model's reply (<c>{"target_canvas": …, "instruction_caption": …}</c>, or the caption
    /// alone) into a minified <c>{"instruction_caption": …}</c>, or says why it cannot. A reply that
    /// parses but breaks the schema is an error too: a caption the image model reads wrongly is
    /// worse than none, because it looks finished.
    /// </summary>
    public static InstructionCaptionResult FromModelReply(string reply)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(ExtractObject(reply));
        }
        catch (JsonException ex)
        {
            return InstructionCaptionResult.Fail($"The reply is not valid JSON: {ex.Message}");
        }

        if (root is not JsonObject rootObject
            || !rootObject.TryGetPropertyValue(RootKey, out var captionNode)
            || captionNode is not JsonObject caption)
        {
            return InstructionCaptionResult.Fail($"The reply has no \"{RootKey}\" object.");
        }

        var ordered = new JsonObject();
        foreach (var key in KeyOrder)
        {
            if (!caption.TryGetPropertyValue(key, out var value))
                continue; // left missing for Verify to name

            ordered[key] = value is JsonArray entries
                ? new JsonArray([.. entries.Select(OrderEntry)])
                : value?.DeepClone();
        }

        var json = new JsonObject { [RootKey] = ordered }.ToJsonString(Compact);
        var problems = Verify(json);
        return problems.Count == 0
            ? InstructionCaptionResult.Ok(json)
            : InstructionCaptionResult.Fail("The caption breaks the schema: " + string.Join("; ", problems));
    }

    /// <summary>
    /// The rules of Ideogram's <c>CaptionVerifier</c> for instruction captions. Returns one line per
    /// problem; empty means the image model gets the shape it was trained on.
    /// </summary>
    public static IReadOnlyList<string> Verify(string json)
    {
        var problems = new List<string>();
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            problems.Add($"invalid JSON: {ex.Message}");
            return problems;
        }

        if (root is not JsonObject rootObject)
        {
            problems.Add("root: expected a JSON object");
            return problems;
        }

        var unknown = rootObject.Select(p => p.Key).Where(k => k != RootKey).ToList();
        if (unknown.Count > 0)
            problems.Add($"root: unknown keys [{string.Join(", ", unknown)}]");

        if (!rootObject.TryGetPropertyValue(RootKey, out var captionNode) || captionNode is not JsonObject caption)
        {
            problems.Add($"{RootKey}: expected an object");
            return problems;
        }

        var missing = KeyOrder.Where(k => !caption.ContainsKey(k)).ToList();
        if (missing.Count > 0)
        {
            problems.Add($"{RootKey}: keys [{string.Join(", ", missing)}] must exist");
            return problems;
        }

        CheckKeyOrder(caption, KeyOrder, RootKey, problems);

        if (!IsString(caption["high_level_instruction"]))
            problems.Add($"{RootKey}.high_level_instruction: expected a string");

        foreach (var key in KeyOrder.Skip(1))
        {
            if (caption[key] is not JsonArray entries)
            {
                problems.Add($"{RootKey}.{key}: expected a list");
                continue;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var path = $"{RootKey}.{key}[{i}]";
                if (entries[i] is not JsonObject entry)
                {
                    problems.Add($"{path}: expected an object");
                    continue;
                }

                var entryMissing = EntryKeyOrder.Where(k => !entry.ContainsKey(k)).ToList();
                if (entryMissing.Count > 0)
                {
                    problems.Add($"{path}: keys [{string.Join(", ", entryMissing)}] must exist");
                    continue;
                }

                CheckKeyOrder(entry, EntryKeyOrder, path, problems);
                foreach (var field in EntryKeyOrder)
                {
                    if (!IsString(entry[field]))
                        problems.Add($"{path}.{field}: expected a string");
                }
            }
        }

        return problems;
    }

    /// <summary>True when the text is an instruction caption at all, valid or not.</summary>
    public static bool LooksLikeInstructionCaption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
            return false;
        try
        {
            return JsonNode.Parse(text) is JsonObject root && root.ContainsKey(RootKey);
        }
        // ArgumentException: a key that appears twice in one object.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The JSON object in a reply, from its first <c>{</c> to its last <c>}</c>. Local models put a
    /// sentence or a code fence around it now and then even when told not to.
    /// </summary>
    private static string ExtractObject(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        return start >= 0 && end > start ? reply[start..(end + 1)] : reply;
    }

    private static JsonNode? OrderEntry(JsonNode? entry)
    {
        if (entry is not JsonObject obj)
            return entry?.DeepClone();

        var ordered = new JsonObject();
        foreach (var key in EntryKeyOrder)
        {
            if (obj.TryGetPropertyValue(key, out var value))
                ordered[key] = value?.DeepClone();
        }
        return ordered;
    }

    private static void CheckKeyOrder(JsonObject obj, IReadOnlyList<string> expected, string path, List<string> problems)
    {
        var present = obj.Select(p => p.Key).Where(expected.Contains).ToList();
        if (!present.SequenceEqual(expected))
            problems.Add($"{path}: key order is [{string.Join(", ", present)}], expected [{string.Join(", ", expected)}]");

        var extra = obj.Select(p => p.Key).Where(k => !expected.Contains(k)).ToList();
        if (extra.Count > 0)
            problems.Add($"{path}: keys [{string.Join(", ", extra)}] are not allowed here");
    }

    private static bool IsString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String;
}

/// <summary>Exactly one of Json/Error is non-null.</summary>
public sealed record InstructionCaptionResult(string? Json, string? Error)
{
    public static InstructionCaptionResult Ok(string json) => new(json, null);

    public static InstructionCaptionResult Fail(string error) => new(null, error);
}

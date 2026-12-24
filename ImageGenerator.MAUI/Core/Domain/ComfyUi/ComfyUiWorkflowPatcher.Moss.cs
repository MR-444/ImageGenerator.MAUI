using System.Text.Json;
using System.Text.Json.Nodes;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;

namespace ImageGenerator.MAUI.Core.Domain.ComfyUi;

public static partial class ComfyUiWorkflowPatcher
{
    private const string MossClipType = "moss_image";

    /// <summary>
    /// The MOSS-Image slot of a workflow whose <c>CLIPLoader.type</c> is <c>moss_image</c>, else null.
    /// A probe, so it never throws; UI-format saves and unparseable files report null.
    /// </summary>
    public static ComfyUiMossSlot? FindMossSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;
            var nodes = CollectNodes(root);
            return IsMossWorkflow(nodes) ? new ComfyUiMossSlot(FindOutputSize(nodes)) : null;
        }
        // ArgumentException: a key that appears twice in one object.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsMossWorkflow(List<(string Id, string ClassType, JsonObject Inputs)> nodes) =>
        nodes.Any(n => n.ClassType == ClipLoaderClass && LiteralText(n.Inputs["type"]) is { } type
                       && type.Equals(MossClipType, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Puts the prompt into the positive text encoder of a MOSS workflow. A layout goes in with its
    /// boxes in pixels of the image this request renders.
    /// </summary>
    private static string PatchMossPrompt(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, ComfyUiRequest request)
    {
        var isLayout = MossLayoutSerializer.IsLayout(request.Prompt);
        if (request.UseJsonPrompt && !isLayout
            && (LayoutFormats.Mismatch(request.Prompt, LayoutFormat.Moss)
                ?? (InstructionCaption.LooksLikeInstructionCaption(request.Prompt)
                    ? "The prompt box holds an Ideogram edit caption, which a MOSS workflow cannot read."
                    : null)) is { } refusal)
            throw new InvalidOperationException(refusal);

        var targets = PositiveTextEncoders(nodes);
        var isPlain = !isLayout && !request.UseJsonPrompt;
        // Structured JSON replaces a wired text, as it does in an Ideogram workflow. Plain text does
        // not, and must not end up in the negative prompt instead.
        if (isPlain && targets.Count > 0)
        {
            targets = [.. targets.Where(t => LiteralText(t.Inputs["text"]) is not null)];
            if (targets.Count == 0) return "no prompt written, the workflow generates its own";
        }
        if (targets.Count == 0)
        {
            if (isPlain) return PatchPlainPrompt(nodes, request.Prompt);
            throw new InvalidOperationException(
                $"This MOSS workflow has no {TextEncodeClass} node wired to a sampler's positive input, "
                + "so there is no place for the structured JSON.");
        }

        var text = request.Prompt;
        if (isLayout)
        {
            var size = FindOutputSize(nodes)?.Resolve(request.AspectRatio, request.Megapixels);
            try { text = MossLayoutSerializer.ToPixels(request.Prompt, size); }
            catch (MossLayoutException ex) { throw new InvalidOperationException(ex.Message, ex); }
        }

        foreach (var target in targets) target.Inputs["text"] = text;
        return $"{(isLayout ? "MOSS layout" : "text")} on positive {TextEncodeClass} node(s) "
               + string.Join(", ", targets.Select(t => t.Id));
    }

    /// <summary>The CLIPTextEncode nodes that feed a <c>positive</c> input, through any nodes in between.</summary>
    private static List<(string Id, string ClassType, JsonObject Inputs)> PositiveTextEncoders(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var byId = nodes.ToDictionary(n => n.Id);
        var found = new HashSet<string>();
        var visited = new HashSet<string>();
        foreach (var node in nodes) Follow(node.Inputs["positive"]);
        // A guider without a negative prompt calls its input "conditioning".
        foreach (var node in nodes.Where(n => n.ClassType == "BasicGuider")) Follow(node.Inputs["conditioning"]);
        return [.. nodes.Where(n => found.Contains(n.Id))];

        void Follow(JsonNode? input)
        {
            if (LinkedId(input) is not { } id || !visited.Add(id) || !byId.TryGetValue(id, out var node)) return;
            if (node.ClassType == TextEncodeClass) found.Add(id);
            else foreach (var pair in node.Inputs)
                if (pair.Key == "positive" || pair.Key.StartsWith("conditioning", StringComparison.Ordinal))
                    Follow(pair.Value);
        }
    }

    /// <summary>
    /// How the empty latents of the graph get their size. Null when there is none, when they differ,
    /// or when a value comes from a node the app cannot compute.
    /// </summary>
    private static ComfyUiOutputSize? FindOutputSize(List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var byId = nodes.ToDictionary(n => n.Id);
        var sizes = nodes
            .Where(n => n.ClassType.StartsWith("Empty", StringComparison.Ordinal)
                        && n.ClassType.Contains("Latent", StringComparison.Ordinal)
                        && n.Inputs.ContainsKey("width") && n.Inputs.ContainsKey("height"))
            .Select(n => SizeOf(n.Inputs))
            .Distinct()
            .ToList();
        return sizes.Count == 1 ? sizes[0] : null;

        ComfyUiOutputSize? SizeOf(JsonObject inputs)
        {
            if (Number(inputs["width"]) is { } width && Number(inputs["height"]) is { } height)
                return new ComfyUiOutputSize((int)width, (int)height);

            if (LinkedId(inputs["width"]) is not { } selectorId
                || !byId.TryGetValue(selectorId, out var selector) || selector.ClassType != ResolutionSelectorClass
                || !IsLinkTo(inputs["width"], selectorId, 0) || !IsLinkTo(inputs["height"], selectorId, 1))
                return null;

            var multiple = selector.Inputs.ContainsKey("multiple") ? Number(selector.Inputs["multiple"]) : 8;
            // Only literals: the app's picks replace those and leave a linked input alone.
            return LiteralText(selector.Inputs["aspect_ratio"]) is { } ratio
                   && selector.Inputs["megapixels"] is { } megapixels
                   && megapixels.GetValueKind() == JsonValueKind.Number && multiple is { } step
                ? new ComfyUiOutputSize(null, null, ratio, megapixels.GetValue<double>(), (int)step)
                : null;
        }

        // A number, or one node that only holds a number.
        double? Number(JsonNode? value) =>
            value?.GetValueKind() == JsonValueKind.Number ? value.GetValue<double>()
            : LinkedId(value) is { } id && byId.TryGetValue(id, out var node)
              && node.Inputs is { Count: 1 } only && only["value"]?.GetValueKind() == JsonValueKind.Number
                ? only["value"]!.GetValue<double>()
                : null;
    }

    private static string? LinkedId(JsonNode? value) =>
        value is JsonArray { Count: 2 } link ? LiteralText(link[0]) : null;

    private static string? LiteralText(JsonNode? value) =>
        value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

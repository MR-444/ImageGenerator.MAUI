using System.Text.Json;
using System.Text.Json.Nodes;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;

namespace ImageGenerator.MAUI.Core.Domain.ComfyUi;

/// <summary>What the patcher changed — the service logs it, tests pin it.</summary>
public sealed record ComfyUiPatchResult(
    string GraphJson,
    string PromptTargetDescription,
    IReadOnlyList<string> SeedNodeIds,
    IReadOnlyList<string> SageAttentionNodeIds,
    IReadOnlyList<string> SageAttentionLoaderIds,
    bool AspectRatioApplied);

/// <summary>
/// Pure transform from an API-format ComfyUI workflow export to the graph actually submitted:
/// injects the prompt, re-rolls the seeds, and applies aspect ratio / megapixels.
/// <para>
/// API format is a top-level map of node-id → {class_type, inputs}; an input value that is a
/// JSON array is a LINK to another node's output. The prompt injection deliberately overwrites
/// links (that is how the app's JSON takes over a wired import_json); everything else only
/// touches literal values. Throws <see cref="InvalidOperationException"/> with user-facing
/// messages on unpatchable templates — the service surfaces them as the job message.
/// </para>
/// </summary>
public static partial class ComfyUiWorkflowPatcher
{
    private const string PromptBuilderClass = "Ideogram4PromptBuilderKJ";
    private const string TextEncodeClass = "CLIPTextEncode";
    private const string LoadImageClass = "LoadImage";
    // VAEEncode, VAEEncodeForInpaint, VAEEncodeTiled: an input image becomes the starting latent.
    private const string VaeEncodeClassPrefix = "VAEEncode";
    private const string ResolutionSelectorClass = "ResolutionSelector";
    private const string ImageScaleToTotalPixelsClass = "ImageScaleToTotalPixels";
    private const string ReferenceLatentClass = "ReferenceLatent";
    private const string CheckpointLoaderClass = "CheckpointLoaderSimple";
    private const string UnetLoaderClass = "UNETLoader";
    private const string UnetLoaderGgufClass = "UnetLoaderGGUF";
    private const string SageAttentionClass = "PathchSageAttentionKJ";
    private const string CustomComboClass = "CustomCombo";
    private const string UltimateUpscaleClass = "UltimateSDUpscale";
    private const string ClipLoaderClass = "CLIPLoader";
    private const string LoraLoaderModelOnlyClass = "LoraLoaderModelOnly";
    private const string Krea2ClipType = "krea2";
    private static readonly string[] SageAttentionLoaderClasses =
        [CheckpointLoaderClass, UnetLoaderClass, UnetLoaderGgufClass];

    // CustomCombo's input names. The option VALUES (e.g. "Quality"/"Default"/"Turbo" in the
    // Ideogram4 sample) are deliberately NOT an enum anywhere in the app: they are arbitrary
    // user-authored workflow data — another workflow's combo may say "euler"/"dpmpp_2m" —
    // so the app treats them as opaque strings end to end.
    private const string ComboChoiceKey = "choice";
    private const string ComboIndexKey = "index";
    private static readonly string[] ComboOptionKeys = ["option1", "option2", "option3", "option4"];

    public static ComfyUiPatchResult Patch(
        string templateJson,
        ComfyUiRequest request,
        DateTimeOffset? now = null,
        bool useSageAttention = false,
        IReadOnlyList<string>? inputImageNames = null)
    {
        if (JsonNode.Parse(templateJson) is not JsonObject root)
            throw new InvalidOperationException("The workflow file does not contain a JSON object.");

        // A UI-format save (normal Ctrl+S / server-side save) carries a top-level "nodes"
        // ARRAY; only the API export can be queued. Conversion is frontend-only — never try.
        if (root["nodes"] is JsonArray)
            throw new InvalidOperationException(
                "This file is a UI-format workflow save. Re-export it from ComfyUI via "
                + "Workflow > Export (API) and replace the file.");

        var nodes = CollectNodes(root);
        if (nodes.Count == 0)
            throw new InvalidOperationException("The workflow contains no nodes.");

        var promptTarget = IsMossWorkflow(nodes) ? PatchMossPrompt(nodes, request)
            : request.UseJsonPrompt ? PatchJsonPrompt(nodes, request.Prompt)
            : PatchPlainPrompt(nodes, request.Prompt);

        var inputImageNote = PatchInputImages(root, nodes, inputImageNames ?? []);
        var upscaleFactorNote = PatchUpscaleFactor(nodes, request.UpscaleFactor);
        var denoiseNote = PatchDenoise(nodes, request.Denoise);
        var seedNodeIds = PatchSeeds(nodes, request.Seed);
        var resolutionNote = PatchResolution(nodes, request.AspectRatio, request.Megapixels);
        var presetNote = PatchQualityPreset(nodes, request.PresetChoice);
        var loraNote = PatchKrea2Lora(root, nodes, request.LoraName, request.LoraStrength);
        var dateNote = PatchFilenamePrefixDates(nodes, now ?? DateTimeOffset.Now);
        var sage = useSageAttention
            ? PatchSageAttention(root, nodes)
            : (NodeIds: [], LoaderIds: []);
        var sageNote = useSageAttention
            ? $"; SageAttention on {sage.LoaderIds.Count} model loader(s)"
            : string.Empty;

        return new ComfyUiPatchResult(
            root.ToJsonString(),
            promptTarget + inputImageNote + upscaleFactorNote + denoiseNote + resolutionNote + presetNote + loraNote + dateNote + sageNote,
            seedNodeIds,
            sage.NodeIds,
            sage.LoaderIds,
            AspectRatioApplied: request.AspectRatio is not null && HasLiteralAspectRatio(nodes));
    }

    /// <summary>
    /// True when the workflow contains a LoadImage node — the marker that it consumes an
    /// input image (img2img / upscale) and the app must upload one before queueing. A probe,
    /// so it never throws; UI-format saves and unparseable files report false.
    /// </summary>
    public static bool HasLoadImageNode(string templateJson) => CountLoadImageNodes(templateJson) > 0;

    /// <summary>
    /// How many input images the workflow takes: one per LoadImage node. Fewer may be attached;
    /// <see cref="Patch"/> removes the slots left empty. A probe, so it never throws; UI-format
    /// saves and unparseable files report 0.
    /// </summary>
    public static int CountLoadImageNodes(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return 0;
            return CollectNodes(root).Count(n => n.ClassType == LoadImageClass);
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// True when an input image reaches a conditioning node's reference input, directly or through
    /// nodes in between such as an upscaler or a VAEEncode: an input named <c>image_&lt;k&gt;</c>,
    /// or a core <c>ReferenceLatent</c> node. The workflow then edits its input images rather than
    /// using one as a starting latent (img2img) or upscaling it. A probe, so it never throws;
    /// UI-format saves and unparseable files report false.
    /// </summary>
    public static bool TakesReferenceImages(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return false;

            return TakesReferenceImages(CollectNodes(root));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TakesReferenceImages(List<(string Id, string ClassType, JsonObject Inputs)> nodes) =>
        LinksFromInputImages(nodes).Any(link =>
            IsImageSlotKey(link.InputKey) || link.ClassType == ReferenceLatentClass);

    private static bool IsImageSlotKey(string key) =>
        key.StartsWith("image_", StringComparison.Ordinal) && int.TryParse(key["image_".Length..], out _);

    /// <summary>
    /// Every link reachable downstream of the LoadImage nodes, as the consuming node and the input
    /// it arrives at. Each node is walked once, so cycles cannot loop.
    /// </summary>
    private static IEnumerable<(string NodeId, string ClassType, string InputKey)> LinksFromInputImages(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var consumers = new Dictionary<string, List<(string NodeId, string ClassType, string InputKey)>>(StringComparer.Ordinal);
        foreach (var (id, classType, inputs) in nodes)
        {
            foreach (var (key, value) in inputs)
            {
                if (value is JsonArray { Count: 2 } link && link[0]?.GetValueKind() == JsonValueKind.String)
                {
                    var source = link[0]!.GetValue<string>();
                    if (!consumers.TryGetValue(source, out var list)) consumers[source] = list = [];
                    list.Add((id, classType, key));
                }
            }
        }

        var pending = new Queue<string>(nodes.Where(n => n.ClassType == LoadImageClass).Select(n => n.Id));
        var seen = new HashSet<string>(pending, StringComparer.Ordinal);
        while (pending.TryDequeue(out var id))
        {
            if (!consumers.TryGetValue(id, out var list)) continue;
            foreach (var consumer in list)
            {
                yield return consumer;
                if (seen.Add(consumer.NodeId)) pending.Enqueue(consumer.NodeId);
            }
        }
    }

    /// <summary>
    /// The workflow's strength (denoise) slot, as its baked value: an input image is VAE-encoded
    /// into the starting latent (img2img or inpainting) and EXACTLY ONE node has a literal numeric
    /// <c>denoise</c> (two would make the target ambiguous, as with the upscale factor). Null
    /// otherwise: text-to-image graphs carry <c>denoise: 1.0</c> too, an upscale graph has no
    /// encoded latent for a lower value to keep, and an edit encodes its images as references,
    /// not as the starting latent. A probe, so it never throws.
    /// </summary>
    public static double? FindDenoiseSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;

            return DenoiseSlotNode(CollectNodes(root)) is { } node
                ? node.Inputs["denoise"]!.GetValue<double>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Shared by probe and patch so the slider's offer and the patch always agree on the target.
    private static (string Id, string ClassType, JsonObject Inputs)? DenoiseSlotNode(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var literal = nodes
            .Where(n => n.Inputs["denoise"]?.GetValueKind() == JsonValueKind.Number)
            .ToList();
        if (literal.Count != 1 || TakesReferenceImages(nodes)) return null;

        var encodesInputImage = LinksFromInputImages(nodes)
            .Any(link => link.ClassType.StartsWith(VaeEncodeClassPrefix, StringComparison.Ordinal));
        return encodesInputImage ? literal[0] : null;
    }

    private static string PatchDenoise(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, double? denoise)
    {
        if (denoise is null) return string.Empty;

        if (DenoiseSlotNode(nodes) is not { } node)
            return "; no img2img denoise slot — workflow keeps its own denoise";

        node.Inputs["denoise"] = denoise;
        return $"; denoise {denoise.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} on {node.ClassType} node {node.Id}";
    }

    /// <summary>
    /// The workflow's resolution slot: its <c>ResolutionSelector</c> nodes, where <see cref="Patch"/>
    /// writes the aspect ratio and megapixels; without one, the single node that scales the input
    /// image to a pixel count (megapixels only: the image sets the aspect ratio). Null otherwise
    /// (the workflow sizes itself), and the UI hides both pickers then. A probe, so it never
    /// throws; UI-format saves and unparseable files report null.
    /// </summary>
    public static ComfyUiResolutionSlot? FindResolutionSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;

            var nodes = CollectNodes(root);
            var selectors = nodes.Where(n => n.ClassType == ResolutionSelectorClass).ToList();
            if (selectors.Count == 0)
            {
                return InputScaleNode(nodes) is { } scale
                    ? new ComfyUiResolutionSlot(scale.Inputs["megapixels"]!.GetValue<double>(), HasAspectRatio: false)
                    : null;
            }

            var literal = selectors
                .Where(n => n.Inputs["megapixels"]?.GetValueKind() == JsonValueKind.Number)
                .Select(n => n.Inputs["megapixels"]!.GetValue<double>())
                .ToList();
            // Each input counts on its own: PatchResolution leaves linked ones alone, so a picker
            // for an input no selector has as a literal would do nothing.
            var hasAspectRatio = HasLiteralAspectRatio(selectors);
            if (literal.Count == 0 && !hasAspectRatio) return null;
            return new ComfyUiResolutionSlot(literal.Count > 0 ? literal.Max() : null, hasAspectRatio);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when an API-format workflow explicitly loads its text encoder as Krea-2. This
    /// literal is more reliable than guessing from a workflow or diffusion-model filename.
    /// A probe, so malformed and UI-format files simply return false.
    /// </summary>
    public static bool IsKrea2Workflow(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return false;
            return IsKrea2Workflow(CollectNodes(root));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsKrea2Workflow(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes) =>
        nodes.Any(n => n.ClassType == ClipLoaderClass
                       && n.Inputs["type"]?.GetValueKind() == JsonValueKind.String
                       && string.Equals(
                           n.Inputs["type"]!.GetValue<string>(), Krea2ClipType,
                           StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Injects ComfyUI's built-in model-only LoRA loader after the Krea-2 diffusion loader.
    /// The new tuple is also appended to <paramref name="nodes"/> so the later SageAttention
    /// pass sees and wraps its model edge, preserving loader -> Sage -> LoRA -> consumers.
    /// </summary>
    private static string PatchKrea2Lora(
        JsonObject root,
        List<(string Id, string ClassType, JsonObject Inputs)> nodes,
        string? loraName,
        double strength)
    {
        if (string.IsNullOrWhiteSpace(loraName)) return string.Empty;
        if (!IsKrea2Workflow(nodes))
            throw new InvalidOperationException(
                "A Krea-2 LoRA is selected, but this workflow has no CLIPLoader with type 'krea2'.");
        if (!double.IsFinite(strength) || strength < -2 || strength > 2)
            throw new InvalidOperationException("Krea-2 LoRA strength must be between -2 and 2.");

        var loaders = nodes
            .Where(n => n.ClassType is UnetLoaderClass or UnetLoaderGgufClass)
            .ToList();
        if (loaders.Count != 1)
            throw new InvalidOperationException(
                "Krea-2 LoRA injection needs exactly one UNETLoader or UnetLoaderGGUF model source.");

        var loader = loaders[0];
        var consumers = nodes
            .Where(n => n.Id != loader.Id)
            .SelectMany(n => n.Inputs
                .Where(input => IsLinkTo(input.Value, loader.Id, 0))
                .Select(input => (Node: n, InputKey: input.Key)))
            .ToList();
        if (consumers.Count == 0)
            throw new InvalidOperationException(
                "The Krea-2 model loader has no MODEL consumer to receive the selected LoRA.");

        var loraId = "emberforge:krea2-lora";
        var suffix = 2;
        while (root.ContainsKey(loraId)) loraId = $"emberforge:krea2-lora:{suffix++}";

        var inputs = new JsonObject
        {
            ["model"] = new JsonArray(loader.Id, 0),
            ["lora_name"] = loraName,
            ["strength_model"] = strength
        };
        root[loraId] = new JsonObject
        {
            ["class_type"] = LoraLoaderModelOnlyClass,
            ["inputs"] = inputs
        };

        foreach (var consumer in consumers)
            consumer.Node.Inputs[consumer.InputKey] = new JsonArray(loraId, 0);

        nodes.Add((loraId, LoraLoaderModelOnlyClass, inputs));
        return $"; Krea-2 LoRA '{loraName}' at {strength:0.##}";
    }

    /// <summary>
    /// The workflow's upscale-factor slot: EXACTLY ONE <c>UltimateSDUpscale</c> node with a
    /// literal numeric <c>upscale_by</c> (two would make the target ambiguous — same rule as
    /// the CustomCombo preset). Null otherwise — the UI hides the factor picker then. A probe,
    /// so it never throws.
    /// </summary>
    public static double? FindUpscaleFactorSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;

            var candidates = LiteralUpscaleNodes(CollectNodes(root));
            return candidates.Count == 1
                ? candidates[0].Inputs["upscale_by"]!.GetValue<double>()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<(string Id, string ClassType, JsonObject Inputs)> LiteralUpscaleNodes(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes) =>
    [
        .. nodes
            .Where(n => n.ClassType == UltimateUpscaleClass
                        && n.Inputs["upscale_by"]?.GetValueKind() == JsonValueKind.Number)
    ];

    private static string PatchUpscaleFactor(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, double? factor)
    {
        if (factor is null) return string.Empty;

        var targets = LiteralUpscaleNodes(nodes);
        if (targets.Count == 0)
            return "; no UltimateSDUpscale node — workflow keeps its own upscale factor";

        foreach (var (_, _, inputs) in targets)
        {
            inputs["upscale_by"] = factor;
        }
        return $"; upscale_by on {targets.Count} {UltimateUpscaleClass} node(s)";
    }

    /// <summary>
    /// Writes the uploaded images into the LoadImage nodes, image 1 into slot 1 and so on, and
    /// removes the slots left without an image together with every link to them, so a workflow
    /// built for five references also runs with one. A slot is its LoadImage node plus every
    /// node whose title carries the same <c>[slot k]</c> marker as that LoadImage (e.g. the
    /// scale and VAEEncode nodes of a reference chain, whose image inputs are required); the
    /// inputs that consume a removed node must be optional. The uploaded name (possibly
    /// "subfolder/name") resolves against the server's input directory; it overwrites a link
    /// there too, since the app's upload is authoritative.
    /// </summary>
    private static string PatchInputImages(
        JsonObject root,
        List<(string Id, string ClassType, JsonObject Inputs)> nodes,
        IReadOnlyList<string> inputImageNames)
    {
        var slots = InputImageSlots(nodes);
        if (slots.Count == 0)
        {
            // An image attached to a workflow without a LoadImage input is simply unused —
            // same keep-the-workflow's-own-value convention as resolution/preset.
            return string.Empty;
        }

        if (inputImageNames.Count == 0)
            throw new InvalidOperationException(
                "This workflow has a LoadImage input and needs a source image — add one in "
                + "the Input Image card (e.g. via 'Use as input' on a gallery image).");

        for (var i = 0; i < slots.Count && i < inputImageNames.Count; i++)
        {
            slots[i].Inputs["image"] = inputImageNames[i];
        }

        var emptySlots = slots.Skip(inputImageNames.Count).ToList();
        if (emptySlots.Count == 0)
            return $"; {inputImageNames.Count} image(s) on {slots.Count} {LoadImageClass} node(s)";

        var unused = emptySlots.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var emptyMarkers = emptySlots
            .Select(n => SlotMarker(root, n.Id))
            .OfType<int>()
            .ToHashSet();
        var markedNodes = nodes
            .Where(n => !unused.Contains(n.Id)
                        && SlotMarker(root, n.Id) is { } marker
                        && emptyMarkers.Contains(marker))
            .Select(n => n.Id)
            .ToList();
        unused.UnionWith(markedNodes);

        foreach (var id in unused)
        {
            root.Remove(id);
        }
        nodes.RemoveAll(n => unused.Contains(n.Id));
        foreach (var (_, _, inputs) in nodes)
        {
            var links = inputs
                .Where(p => p.Value is JsonArray link && link.Count == 2
                            && link[0]?.GetValueKind() == JsonValueKind.String
                            && unused.Contains(link[0]!.GetValue<string>()))
                .Select(p => p.Key)
                .ToList();
            foreach (var key in links)
            {
                inputs.Remove(key);
            }
        }

        var markedNote = markedNodes.Count > 0 ? $" with {markedNodes.Count} [slot k] node(s)" : string.Empty;
        return $"; {inputImageNames.Count} image(s) on {slots.Count} {LoadImageClass} node(s), "
               + $"{emptySlots.Count} empty slot(s) removed{markedNote}";
    }

    /// <summary>The k of a <c>[slot k]</c> marker in the node's <c>_meta.title</c>, or null.</summary>
    private static int? SlotMarker(JsonObject root, string nodeId)
    {
        if (root[nodeId]?["_meta"]?["title"] is not JsonValue title
            || title.GetValueKind() != JsonValueKind.String)
            return null;

        var match = SlotMarkerPattern().Match(title.GetValue<string>());
        return match.Success && int.TryParse(match.Groups[1].ValueSpan, out var k) ? k : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[slot (\d+)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SlotMarkerPattern();

    /// <summary>
    /// The LoadImage nodes in slot order. A node wired into an input named <c>image_&lt;k&gt;</c>
    /// (e.g. a conditioning node's reference inputs) takes slot k, so image 1 lands where the
    /// workflow expects the image being edited, whatever the node ids are; the rest follow by
    /// node id.
    /// </summary>
    private static List<(string Id, string ClassType, JsonObject Inputs)> InputImageSlots(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var loadImages = nodes.Where(n => n.ClassType == LoadImageClass).ToList();
        int SlotOf(string id)
        {
            var best = int.MaxValue;
            foreach (var (_, _, inputs) in nodes)
            {
                foreach (var (key, value) in inputs)
                {
                    if (value is JsonArray link && link.Count == 2
                        && link[0]?.GetValueKind() == JsonValueKind.String
                        && link[0]!.GetValue<string>() == id
                        && key.StartsWith("image_", StringComparison.Ordinal)
                        && int.TryParse(key["image_".Length..], out var k))
                    {
                        best = Math.Min(best, k);
                    }
                }
            }
            return best;
        }

        // OrderBy is stable, so equal slots keep CollectNodes' node-id order.
        return [.. loadImages.OrderBy(n => SlotOf(n.Id))];
    }

    /// <summary>
    /// Runtime-only SageAttention injection. Each supported loader's MODEL output (slot 0)
    /// gets one shared patch node for all consumers that are not already Sage-wrapped. This
    /// naturally puts the patch before LoRA / guider / scaling nodes without touching a
    /// CheckpointLoaderSimple's CLIP or VAE outputs (slots 1 and 2).
    /// </summary>
    private static (List<string> NodeIds, List<string> LoaderIds) PatchSageAttention(
        JsonObject root,
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var sageNodeIds = new List<string>();
        var coveredLoaderIds = new List<string>();
        var nextId = 1;

        foreach (var loader in nodes.Where(n => SageAttentionLoaderClasses.Contains(n.ClassType)))
        {
            var edges = nodes
                .Where(n => n.Id != loader.Id)
                .SelectMany(n => n.Inputs
                    .Where(input => IsLinkTo(input.Value, loader.Id, 0))
                    .Select(input => (Node: n, InputKey: input.Key)))
                .ToList();

            // A loader with no MODEL consumer cannot accelerate anything and must not make an
            // otherwise unsupported graph look successfully patched.
            if (edges.Count == 0) continue;

            coveredLoaderIds.Add(loader.Id);

            var alreadyWrapped = edges
                .Where(edge => edge.Node.ClassType == SageAttentionClass)
                .Select(edge => edge.Node.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            sageNodeIds.AddRange(alreadyWrapped);

            var uncovered = edges
                .Where(edge => edge.Node.ClassType != SageAttentionClass)
                .ToList();
            if (uncovered.Count == 0) continue;

            string sageId;
            do
            {
                sageId = $"emberforge:sage:{nextId++}";
            } while (root.ContainsKey(sageId));

            root[sageId] = new JsonObject
            {
                ["class_type"] = SageAttentionClass,
                ["inputs"] = new JsonObject
                {
                    ["model"] = new JsonArray(loader.Id, 0),
                    ["sage_attention"] = "auto"
                }
            };

            foreach (var edge in uncovered)
            {
                edge.Node.Inputs[edge.InputKey] = new JsonArray(sageId, 0);
            }
            sageNodeIds.Add(sageId);
        }

        if (coveredLoaderIds.Count == 0)
        {
            throw new InvalidOperationException(
                "SageAttention is enabled, but this workflow has no supported MODEL edge. "
                + "Use CheckpointLoaderSimple, UNETLoader, or UnetLoaderGGUF, or turn off "
                + "'Use SageAttention' in Settings.");
        }

        return (sageNodeIds, coveredLoaderIds);
    }

    private static bool IsLinkTo(JsonNode? value, string nodeId, int outputSlot) =>
        value is JsonArray { Count: 2 } link
        && link[0]?.GetValueKind() == JsonValueKind.String
        && link[0]!.GetValue<string>() == nodeId
        && link[1]?.GetValueKind() == JsonValueKind.Number
        && link[1]!.GetValue<int>() == outputSlot;

    /// <summary>
    /// The workflow's swappable model slot: the lowest-id <c>CheckpointLoaderSimple</c> with a
    /// LITERAL ckpt_name wins; otherwise EXACTLY ONE <c>UNETLoader</c> with a literal unet_name
    /// qualifies (multi-UNET graphs are deliberate pairings — see <see cref="ComfyUiModelSlot"/>).
    /// Null when neither exists (link-driven, UI-format save, or unparseable) — the UI hides
    /// the model picker then. A probe, so it never throws.
    /// </summary>
    public static ComfyUiModelSlot? FindBakedModelSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;

            var nodes = CollectNodes(root);

            var checkpoints = LiteralLoaders(nodes, CheckpointLoaderClass, "ckpt_name");
            if (checkpoints.Count > 0)
                return new ComfyUiModelSlot(
                    ComfyUiLoaderKind.Checkpoint,
                    checkpoints[0].Inputs["ckpt_name"]!.GetValue<string>());

            var unets = LiteralLoaders(nodes, UnetLoaderClass, "unet_name");
            if (unets.Count == 1)
                return new ComfyUiModelSlot(
                    ComfyUiLoaderKind.Unet,
                    unets[0].Inputs["unet_name"]!.GetValue<string>());

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<(string Id, string ClassType, JsonObject Inputs)> LiteralLoaders(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, string classType, string inputKey) =>
    [
        .. nodes
            .Where(n => n.ClassType == classType
                        && n.Inputs[inputKey]?.GetValueKind() == JsonValueKind.String)
    ];

    /// <summary>
    /// The workflow's quality-preset slot: EXACTLY ONE <c>CustomCombo</c> node (counting all
    /// of them — the class is generic, so two combos make the target ambiguous) whose
    /// <c>choice</c> is a literal string and which carries at least one non-empty literal
    /// option1..option4. Null otherwise — the UI hides the preset picker then. A probe, so it
    /// never throws.
    /// </summary>
    public static ComfyUiQualityPresetSlot? FindQualityPresetSlot(string templateJson)
    {
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject root || root["nodes"] is JsonArray)
                return null;

            var combo = SingleLiteralCombo(CollectNodes(root));
            if (combo is null) return null;

            // The picker wants labels only; the positional (possibly empty) slots stay an
            // implementation detail of the index computation in PatchQualityPreset.
            return new ComfyUiQualityPresetSlot(
                combo.Value.Baked,
                (string[])[.. combo.Value.Options.Where(o => !string.IsNullOrEmpty(o))]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Shared by probe and patch so the picker's offer and the patch always agree on the
    /// target node — same invariant as FindBakedModelSlot/PatchModel. Null when the workflow
    /// has zero or multiple CustomCombo nodes, a link-driven choice, or no usable options.
    /// </summary>
    private static (string Id, JsonObject Inputs, string Baked, List<string> Options)? SingleLiteralCombo(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var combos = nodes.Where(n => n.ClassType == CustomComboClass).ToList();
        if (combos.Count != 1) return null;

        var (id, _, inputs) = combos[0];
        if (inputs[ComboChoiceKey]?.GetValueKind() != JsonValueKind.String) return null;

        // Option slots are positional widgets; empty string = unused slot. Order matters —
        // the slot position is what the node's index input encodes (0-based).
        var options = ComboOptionKeys
            .Select(key => inputs[key]?.GetValueKind() == JsonValueKind.String
                ? inputs[key]!.GetValue<string>()
                : string.Empty)
            .ToList();
        if (options.All(string.IsNullOrEmpty)) return null;

        return (id, inputs, inputs[ComboChoiceKey]!.GetValue<string>(), options);
    }

    private static string PatchQualityPreset(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, string? presetChoice)
    {
        if (presetChoice is null) return string.Empty;

        // Belt-and-braces for a template edited after selection — the picker is hidden when
        // no slot qualifies, mirroring PatchModel's no-op note.
        var combo = SingleLiteralCombo(nodes);
        if (combo is null)
            return "; no unambiguous CustomCombo — workflow keeps its own preset";

        var (id, inputs, _, options) = combo.Value;
        var slotPosition = options.IndexOf(presetChoice);
        if (slotPosition < 0)
            return "; preset not among the CustomCombo options — workflow keeps its own preset";

        // The node carries BOTH a choice string and a 0-based slot index; which one its
        // execution reads is implementation-defined, so set the pair consistently. A
        // link-driven index stays untouched (same rule as link-driven seeds).
        inputs[ComboChoiceKey] = presetChoice;
        if (inputs[ComboIndexKey]?.GetValueKind() == JsonValueKind.Number)
        {
            inputs[ComboIndexKey] = slotPosition;
        }
        return $"; choice+index on {CustomComboClass} node {id}";
    }

    private static List<(string Id, string ClassType, JsonObject Inputs)> CollectNodes(JsonObject root)
    {
        var nodes = new List<(string, string, JsonObject)>();
        foreach (var (id, value) in root)
        {
            if (value is JsonObject node
                && node["class_type"]?.GetValueKind() == JsonValueKind.String
                && node["inputs"] is JsonObject inputs)
            {
                nodes.Add((id, node["class_type"]!.GetValue<string>(), inputs));
            }
        }
        // Deterministic "first node" rule: numeric ids ascending, non-numeric after, ordinal.
        return
        [
            .. nodes
                .OrderBy(n => int.TryParse(n.Item1, out var numeric) ? numeric : int.MaxValue)
                .ThenBy(n => n.Item1, StringComparer.Ordinal)
        ];
    }

    private static string PatchJsonPrompt(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, string prompt)
    {
        if (LayoutFormats.Mismatch(prompt, LayoutFormat.Ideogram) is { } refusal)
            throw new InvalidOperationException(refusal);

        var builders = nodes.Where(n => n.ClassType == PromptBuilderClass).ToList();
        foreach (var (_, _, inputs) in builders)
        {
            // Overwrites a wired link if present — the whole point is that the app's JSON
            // becomes authoritative ("always" beats the node's own editor state).
            inputs["import_json"] = prompt;
            inputs["import_mode"] = "always";
        }

        // The builder can be wired as a mere VIEWER (its prompt output feeding only a preview)
        // while the conditioning comes from a CLIPTextEncode whose text is a frozen caption-
        // JSON literal — the user's workflow_MR export has exactly that shape. Replace every
        // such JSON literal too; non-JSON literals (plain/negative prompts) stay untouched.
        var jsonLiteralEncodes = nodes
            .Where(n => n.ClassType == TextEncodeClass
                        && n.Inputs["text"]?.GetValueKind() == JsonValueKind.String
                        && LooksLikeJsonObject(n.Inputs["text"]!.GetValue<string>()))
            .ToList();
        foreach (var (_, _, inputs) in jsonLiteralEncodes)
        {
            inputs["text"] = prompt;
        }

        if (builders.Count == 0 && jsonLiteralEncodes.Count == 0)
            throw new InvalidOperationException(
                $"This workflow has no {PromptBuilderClass} node and no caption-JSON "
                + $"{TextEncodeClass} literal to receive the structured JSON — uncheck "
                + "'Structured JSON prompt' or pick an Ideogram workflow.");

        return $"import_json on {builders.Count} {PromptBuilderClass} node(s)"
               + $" + text on {jsonLiteralEncodes.Count} JSON-literal {TextEncodeClass} node(s)";
    }

    private static bool LooksLikeJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static string PatchPlainPrompt(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, string prompt)
    {
        // The upscale pass gets the render's prompt. Another model has no use for a layout's boxes.
        if (MossLayoutSerializer.IsLayout(prompt)) prompt = MossLayoutSerializer.CaptionOf(prompt);

        // Lowest-id CLIPTextEncode with a LITERAL text wins: deterministic, hits the positive
        // prompt in stock graphs, and never hijacks a link-driven encoder.
        var target = nodes.FirstOrDefault(n =>
            n.ClassType == TextEncodeClass
            && n.Inputs["text"]?.GetValueKind() == JsonValueKind.String);
        if (target.Inputs is null)
            throw new InvalidOperationException(
                "No editable text input found — this workflow's prompt is driven by a builder "
                + "node; check 'Structured JSON prompt' instead.");

        target.Inputs["text"] = prompt;
        return $"text on {TextEncodeClass} node {target.Id}";
    }

    private static List<string> PatchSeeds(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, long seed)
    {
        // ComfyUI's "randomize after generate" lives in the frontend; an API submission reuses
        // whatever literal the export froze, yielding the identical image every run. Re-roll
        // every literal numeric seed-like input; links and strings stay untouched.
        var patched = new List<string>();
        foreach (var (id, _, inputs) in nodes)
        {
            var touched = false;
            foreach (var key in new[] { "seed", "noise_seed" })
            {
                if (inputs[key]?.GetValueKind() == JsonValueKind.Number)
                {
                    inputs[key] = seed;
                    touched = true;
                }
            }
            if (touched) patched.Add(id);
        }
        return patched;
    }

    /// <summary>True when a ResolutionSelector has its own aspect ratio, which is the only one
    /// <see cref="PatchResolution"/> replaces.</summary>
    private static bool HasLiteralAspectRatio(
        IEnumerable<(string Id, string ClassType, JsonObject Inputs)> nodes) =>
        nodes.Any(n => n.ClassType == ResolutionSelectorClass
                       && n.Inputs["aspect_ratio"]?.GetValueKind() == JsonValueKind.String);

    private static string PatchResolution(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes,
        string? aspectRatio, double? megapixels)
    {
        if (aspectRatio is null && megapixels is null) return string.Empty;

        var selectors = nodes.Where(n => n.ClassType == ResolutionSelectorClass).ToList();
        if (selectors.Count == 0)
        {
            // The input image sets the aspect ratio; the megapixels go to the node that scales it.
            if (megapixels is not null && InputScaleNode(nodes) is { } scale)
            {
                scale.Inputs["megapixels"] = megapixels;
                return $"; megapixels on {ImageScaleToTotalPixelsClass} node {scale.Id}";
            }
            return "; no ResolutionSelector node — workflow keeps its own resolution";
        }

        // Only literals are patched; a linked input belongs to the workflow's own wiring.
        var patchedNodes = 0;
        var keptInputs = 0;
        foreach (var (_, _, inputs) in selectors)
        {
            var touched = false;
            if (aspectRatio is not null)
            {
                if (inputs["aspect_ratio"]?.GetValueKind() == JsonValueKind.String)
                {
                    inputs["aspect_ratio"] = aspectRatio;
                    touched = true;
                }
                else keptInputs++;
            }
            if (megapixels is not null)
            {
                if (inputs["megapixels"]?.GetValueKind() == JsonValueKind.Number)
                {
                    inputs["megapixels"] = megapixels;
                    touched = true;
                }
                else keptInputs++;
            }
            if (touched) patchedNodes++;
        }

        if (patchedNodes == 0)
            return "; no literal ResolutionSelector input — workflow keeps its own resolution";
        var kept = keptInputs == 0 ? string.Empty : $" ({keptInputs} linked input(s) kept)";
        return $"; resolution on {patchedNodes} ResolutionSelector node(s){kept}";
    }

    /// <summary>
    /// The node that scales the input image to the working size: EXACTLY ONE
    /// <c>ImageScaleToTotalPixels</c> with a literal <c>megapixels</c>, fed (directly or through
    /// other nodes) by a LoadImage. Shared by probe and patch so the picker's offer and the patch
    /// agree on the target.
    /// </summary>
    private static (string Id, string ClassType, JsonObject Inputs)? InputScaleNode(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes)
    {
        var scaled = LinksFromInputImages(nodes)
            .Where(link => link.ClassType == ImageScaleToTotalPixelsClass)
            .Select(link => link.NodeId)
            .ToHashSet(StringComparer.Ordinal);
        var candidates = nodes
            .Where(n => scaled.Contains(n.Id)
                        && n.Inputs["megapixels"]?.GetValueKind() == JsonValueKind.Number)
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static string PatchFilenamePrefixDates(
        List<(string Id, string ClassType, JsonObject Inputs)> nodes, DateTimeOffset now)
    {
        // ComfyUI's %date:FORMAT% tokens are expanded by the BROWSER frontend at queue time;
        // the server takes filename_prefix literally, and the ':' inside an unexpanded token
        // is path-invalid on Windows (SaveImage fails with WinError 267). Expand them here so
        // raw API exports keep their dated server subfolders when queued by the app.
        var expanded = 0;
        foreach (var (_, _, inputs) in nodes)
        {
            if (inputs["filename_prefix"]?.GetValueKind() != JsonValueKind.String) continue;

            var text = inputs["filename_prefix"]!.GetValue<string>();
            var replaced = ExpandDateTokens(text, now);
            if (replaced != text)
            {
                inputs["filename_prefix"] = replaced;
                expanded++;
            }
        }
        return expanded == 0 ? string.Empty : $"; %date% expanded on {expanded} filename_prefix input(s)";
    }

    private static string ExpandDateTokens(string text, DateTimeOffset now)
    {
        var start = text.IndexOf("%date", StringComparison.Ordinal);
        if (start < 0) return text;

        var result = new System.Text.StringBuilder(text.Length);
        var pos = 0;
        while (pos < text.Length)
        {
            var tokenStart = text.IndexOf("%date", pos, StringComparison.Ordinal);
            if (tokenStart < 0)
            {
                result.Append(text, pos, text.Length - pos);
                break;
            }
            result.Append(text, pos, tokenStart - pos);

            var afterDate = tokenStart + "%date".Length;
            if (afterDate < text.Length && text[afterDate] == '%')
            {
                // Bare %date% — the frontend's default format.
                result.Append(FormatDateSpec("yyyyMMddhhmmss", now));
                pos = afterDate + 1;
            }
            else if (afterDate < text.Length && text[afterDate] == ':'
                                             && text.IndexOf('%', afterDate + 1) is var specEnd and >= 0)
            {
                result.Append(FormatDateSpec(text[(afterDate + 1)..specEnd], now));
                pos = specEnd + 1;
            }
            else
            {
                // Unterminated token — leave verbatim rather than guess.
                result.Append(text, tokenStart, text.Length - tokenStart);
                pos = text.Length;
            }
        }
        return result.ToString();
    }

    private static string FormatDateSpec(string spec, DateTimeOffset now)
    {
        // The frontend's format chars; "hh" is 24-hour. Positional scan, longest token first,
        // so already-substituted digits can never be re-matched (unlike sequential Replace).
        var result = new System.Text.StringBuilder(spec.Length + 8);
        var tokens = DateTokens(now);
        var pos = 0;
        while (pos < spec.Length)
        {
            var matched = false;
            foreach (var (token, value) in tokens)
            {
                if (string.CompareOrdinal(spec, pos, token, 0, token.Length) == 0)
                {
                    result.Append(value);
                    pos += token.Length;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                result.Append(spec[pos]);
                pos++;
            }
        }
        return result.ToString();
    }

    private static (string Token, string Value)[] DateTokens(DateTimeOffset now) =>
    [
        ("yyyy", now.Year.ToString("D4")),
        ("yy", (now.Year % 100).ToString("D2")),
        ("MM", now.Month.ToString("D2")),
        ("M", now.Month.ToString()),
        ("dd", now.Day.ToString("D2")),
        ("d", now.Day.ToString()),
        ("hh", now.Hour.ToString("D2")),
        ("h", now.Hour.ToString()),
        ("mm", now.Minute.ToString("D2")),
        ("m", now.Minute.ToString()),
        ("ss", now.Second.ToString("D2")),
        ("s", now.Second.ToString()),
    ];
}

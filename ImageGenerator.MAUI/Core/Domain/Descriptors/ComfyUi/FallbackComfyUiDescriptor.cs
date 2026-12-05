using System.Globalization;
using ImageGenerator.MAUI.Core.Domain.Descriptors.Interfaces;
using ImageGenerator.MAUI.Core.Domain.Entities;
using ImageGenerator.MAUI.Core.Domain.ValueObjects;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;
using ImageGenerator.MAUI.Shared.Constants;

namespace ImageGenerator.MAUI.Core.Domain.Descriptors.ComfyUi;

/// <summary>
/// Handles every "comfyui/*" model id. ComfyUI "models" are the user's own workflow
/// templates (API-format exports scanned from disk), so there are no per-model descriptors
/// and no seed entries — one fallback covers them all, mirroring FallbackPollinationsDescriptor.
/// Not registered in DI; the registry holds it internally.
/// </summary>
public sealed class FallbackComfyUiDescriptor : IPayloadBuilder, ICapabilityProvider, IMetadataDescriber
{
    // ComfyUI's built-in ResolutionSelector node (comfy_extras.nodes_resolution) — these are
    // its aspect_ratio combo values VERBATIM; the workflow patcher writes the selected string
    // straight into that node, so the list must not be reworded.
    private static readonly string[] ResolutionSelectorAspectRatios =
    [
        "1:1 (Square)", "3:2 (Photo)", "4:3 (Standard)", "16:9 (Widescreen)",
        "21:9 (Ultrawide)", "2:3 (Portrait Photo)", "3:4 (Portrait Standard)",
        "9:16 (Portrait Widescreen)"
    ];

    // Megapixel presets for the same node's quality knob (FLOAT 0.1-16; 1.0 ≈ 1024×1024).
    // Surfaced through the shared resolution picker; Build parses the leading number.
    // "1.0 MP" leads so first-time selection defaults sensibly (RefreshCapabilities falls
    // back to options[0] — same default-first convention as Ideogram's AutoResolution).
    private static readonly string[] MegapixelOptions =
        ["1.0 MP", "0.5 MP", "1.5 MP", "2.0 MP", "3.0 MP", "4.0 MP"];

    // Above 4 MP many models fall apart, so these are offered only up to the megapixels a
    // workflow was exported with (MegapixelOptionsFor). 16 is ResolutionSelector's maximum.
    private static readonly double[] HighMegapixels = [6, 8, 12, 16];
    private const double StandardMaxMegapixels = 4;
    private const double SelectorMaxMegapixels = 16;

    /// <summary>
    /// The megapixel options for a workflow whose ResolutionSelector was exported at
    /// <paramref name="bakedMegapixels"/>: the standard list up to 4 MP, plus the higher values up
    /// to the baked one (the baked value itself included). Render time grows faster than the pixel
    /// count, so options above 4 MP carry a "slow" note; the leading number still parses.
    /// </summary>
    internal static IReadOnlyList<string> MegapixelOptionsFor(double? bakedMegapixels)
    {
        if (bakedMegapixels is not { } baked || baked <= StandardMaxMegapixels) return MegapixelOptions;

        var ceiling = Math.Min(baked, SelectorMaxMegapixels);
        var high = HighMegapixels.Where(mp => mp <= ceiling).ToList();
        if (!high.Contains(ceiling)) high.Add(ceiling);
        return [.. MegapixelOptions, .. high.Select(FormatHighMegapixels)];
    }

    /// <summary>The option in <paramref name="options"/> for <paramref name="megapixels"/>, or null.</summary>
    internal static string? MegapixelOption(IReadOnlyList<string> options, double? megapixels) =>
        megapixels is { } mp ? options.FirstOrDefault(opt => ParseMegapixels(opt) == mp) : null;

    private static string FormatHighMegapixels(double mp) =>
        mp.ToString("0.0", CultureInfo.InvariantCulture) + (mp >= 12 ? " MP (very slow)" : " MP (slow)");

    public string ModelId => "_fallback_comfyui";

    public ModelCapabilities Capabilities => new(
        SafetyTolerance: false, PromptUpsampling: false, OutputQuality: false,
        AspectRatio: true, CustomDimensions: false, Seed: true, ImagePrompt: false,
        AspectRatioLabel: "Aspect ratio", AspectRatios: ResolutionSelectorAspectRatios,
        Resolutions: MegapixelOptions,
        JsonPromptEditor: true);

    public object Build(ImageGenerationParameters p) => new ComfyUiRequest(
        WorkflowName: ModelConstants.ComfyUi.WorkflowName(p.Model),
        Prompt: p.Prompt,
        UseJsonPrompt: p.UseJsonPrompt,
        Seed: p.Seed,
        AspectRatio: ResolutionSelectorAspectRatios.Contains(p.AspectRatio, StringComparer.Ordinal)
            ? p.AspectRatio
            : null,
        Megapixels: ParseMegapixels(p.Resolution),
        PresetChoice: string.IsNullOrWhiteSpace(p.ComfyUiPreset) ? null : p.ComfyUiPreset,
        InputImagesBase64: [.. p.ImagePrompts],
        UpscaleFactor: p.ComfyUiUpscaleFactor,
        LoraName: string.IsNullOrWhiteSpace(p.ComfyUiLora) ? null : p.ComfyUiLora,
        LoraStrength: p.ComfyUiLoraStrength,
        Denoise: p.ComfyUiDenoise);

    public IEnumerable<string> Lines(ImageGenerationParameters p)
    {
        yield return $"Workflow: {ModelConstants.ComfyUi.WorkflowName(p.Model)}";
        yield return $"JsonPrompt: {p.UseJsonPrompt}";
        if (ParseMegapixels(p.Resolution) is { } mp)
            yield return $"Megapixels: {mp.ToString(CultureInfo.InvariantCulture)}";
        // Display-only provenance: the workflow's baked-in model — the workflow file alone
        // doesn't say which checkpoint/diffusion model rendered the image.
        if (!string.IsNullOrWhiteSpace(p.ComfyUiModelDisplay))
            yield return $"Model: {p.ComfyUiModelDisplay}";
        if (!string.IsNullOrWhiteSpace(p.ComfyUiPresetDisplay))
            yield return $"Preset: {p.ComfyUiPresetDisplay}";
        if (!string.IsNullOrWhiteSpace(p.ComfyUiLoraDisplay))
        {
            yield return $"LoRA: {p.ComfyUiLoraDisplay}";
            yield return $"LoRA strength: {p.ComfyUiLoraStrength.ToString("0.##", CultureInfo.InvariantCulture)}";
        }
        // Only while the factor is actually in force for THIS render: null means nothing was
        // patched. The view-model owns that guarantee (it clears the value whenever the upscale
        // slot is unreachable — e.g. a chain-target factor with "Upscale after render" off), so a
        // non-null value here means an UltimateSDUpscale really ran: in this workflow, or in the
        // chained upscale pass that produced this file. Don't weaken it back to "the user picked
        // a factor" — that stamped "UpscaleBy" into renders that upscaled nothing.
        // Invariant culture — a de-DE "2,5" broke the Remix metadata reader once already.
        if (p.ComfyUiUpscaleFactor is { } factor)
            yield return $"UpscaleBy: {factor.ToString(CultureInfo.InvariantCulture)}";
        // Set only while the workflow has a strength slot (the view-model clears it otherwise).
        if (p.ComfyUiDenoise is { } denoise)
            yield return $"Denoise: {denoise.ToString("0.##", CultureInfo.InvariantCulture)}";
    }

    // Remix: restore the recipe a ComfyUI render carries that we CAN re-apply — the workflow
    // itself comes back via the model id (comfyui/<name>). Model/Preset lines are display-only
    // provenance: the workflow defines its own model, and re-applying a preset pick would mean
    // threading a value through the async, Preferences-backed picker refresh.
    public void Apply(ImageGenerationParameters p, IReadOnlyDictionary<string, string> meta)
    {
        meta.ApplyBool("JsonPrompt", v => p.UseJsonPrompt = v);
        // Megapixels is stored as the number; Parameters.Resolution holds the picker option
        // string, so reverse-map the number back to its "x.x MP" option when one matches.
        if (FormatMegapixels(meta) is { } option)
            p.Resolution = option;
    }

    /// <summary>
    /// Inverse of the Megapixels writer: maps the stored number back to its option string
    /// (1.5 → "1.5 MP"), but only when it matches a known option. Missing/unparseable/unknown → null.
    /// </summary>
    private static string? FormatMegapixels(IReadOnlyDictionary<string, string> meta)
    {
        if (!meta.TryGetValue("Megapixels", out var raw)
            || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mp))
            return null;
        return MegapixelOptionsFor(SelectorMaxMegapixels).FirstOrDefault(opt => ParseMegapixels(opt) == mp);
    }

    /// <summary>"1.5 MP" → 1.5; anything unparseable → null (the workflow keeps its own value).</summary>
    internal static double? ParseMegapixels(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return null;
        var numberPart = resolution.Split(' ')[0];
        return double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var mp)
            ? mp
            : null;
    }
}

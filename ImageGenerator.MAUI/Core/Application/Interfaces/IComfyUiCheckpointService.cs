using ImageGenerator.MAUI.Core.Domain.ComfyUi;

namespace ImageGenerator.MAUI.Core.Application.Interfaces;

/// <summary>
/// Probes workflow template files for the slots the generator UI surfaces: the baked-in
/// model (read-only display) and the CustomCombo quality preset.
/// </summary>
public interface IComfyUiCheckpointService
{
    /// <summary>
    /// The workflow template's baked model slot (loader kind + baked file name), or null
    /// when the workflow has none — the UI hides the model line then. See
    /// <see cref="ComfyUiModelSlot"/> for the exactly-one-UNETLoader rule.
    /// </summary>
    Task<ComfyUiModelSlot?> GetWorkflowModelSlotAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// The workflow template's quality-preset slot (baked choice + option labels), or null
    /// when the workflow has none — the UI hides the preset picker then. Options come from
    /// the file itself (no server fetch). See <see cref="ComfyUiQualityPresetSlot"/> for the
    /// exactly-one-CustomCombo rule.
    /// </summary>
    Task<ComfyUiQualityPresetSlot?> GetWorkflowQualityPresetSlotAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// True when the workflow declares a literal <c>CLIPLoader.type = "krea2"</c>. This is
    /// the capability marker used to show the host-backed LoRA picker.
    /// </summary>
    Task<bool> GetWorkflowIsKrea2Async(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// How a MOSS-Image workflow (<c>CLIPLoader.type = "moss_image"</c>) gets its size, or null for
    /// every other workflow and for missing or unreadable files.
    /// </summary>
    Task<ComfyUiMossSlot?> GetWorkflowMossSlotAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// How many input images the workflow takes: one per LoadImage node (img2img / edit /
    /// upscale). Above 0 the UI shows the Input Image card, with that many slots. 0 on missing
    /// or unreadable files.
    /// </summary>
    Task<int> GetWorkflowInputImageCountAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// True when the workflow's input images reach an <c>image_&lt;k&gt;</c> input or a
    /// <c>ReferenceLatent</c> node, i.e. it edits them (see
    /// <c>ComfyUiWorkflowPatcher.TakesReferenceImages</c>). False on missing or unreadable files.
    /// </summary>
    Task<bool> GetWorkflowTakesReferenceImagesAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// The workflow's resolution slot (its ResolutionSelector, or else the single node scaling its
    /// input image, with the megapixels it was exported with), or null when it has none: the UI
    /// hides the aspect-ratio and megapixel pickers then. See
    /// <c>ComfyUiWorkflowPatcher.FindResolutionSlot</c>.
    /// </summary>
    Task<ComfyUiResolutionSlot?> GetWorkflowResolutionSlotAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// The workflow designated for the "Upscale after render" chain: the alphabetically first
    /// LoadImage-bearing workflow whose file stem contains "upscale" (case-insensitive) and
    /// that takes no reference images (an edit workflow is never the target).
    /// Null when none exists — the checkbox is hidden then.
    /// </summary>
    Task<string?> FindUpscaleWorkflowNameAsync(CancellationToken ct = default);

    /// <summary>
    /// The workflow's baked UltimateSDUpscale <c>upscale_by</c> factor, or null when it has
    /// no single literal one — the UI hides the factor picker then. See the
    /// exactly-one-node rule on <c>ComfyUiWorkflowPatcher.FindUpscaleFactorSlot</c>.
    /// </summary>
    Task<double?> GetWorkflowUpscaleFactorAsync(string workflowName, CancellationToken ct = default);

    /// <summary>
    /// The workflow's baked img2img strength (denoise), or null when it has no strength slot —
    /// the UI hides the slider then. See <c>ComfyUiWorkflowPatcher.FindDenoiseSlot</c>.
    /// </summary>
    Task<double?> GetWorkflowDenoiseAsync(string workflowName, CancellationToken ct = default);
}

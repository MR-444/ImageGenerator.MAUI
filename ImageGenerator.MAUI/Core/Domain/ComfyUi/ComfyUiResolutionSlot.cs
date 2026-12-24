namespace ImageGenerator.MAUI.Core.Domain.ComfyUi;

/// <summary>
/// What the resolution pickers can patch in a workflow template. Either the workflow has
/// <c>ResolutionSelector</c> nodes, or it scales its input image with a single
/// <c>ImageScaleToTotalPixels</c> (the aspect ratio comes from the image). Only literal inputs count,
/// because linked ones are never patched. <see cref="HasAspectRatio"/> says whether the aspect-ratio
/// picker has a target. <see cref="BakedMegapixels"/> is the highest literal <c>megapixels</c> value
/// among those nodes, null when the megapixel picker has no target; a workflow exported above 4 MP is the author's statement that its model holds up
/// there, so the megapixel picker offers values up to it.
/// </summary>
public sealed record ComfyUiResolutionSlot(double? BakedMegapixels, bool HasAspectRatio = true);

namespace ImageGenerator.MAUI.Core.Domain.ComfyUi;

/// <summary>
/// The resolution slot of a workflow template, which the megapixel picker patches. Either the
/// workflow has <c>ResolutionSelector</c> nodes (<see cref="HasAspectRatio"/>: the aspect-ratio
/// picker patches them too), or it scales its input image with a single
/// <c>ImageScaleToTotalPixels</c> (the aspect ratio comes from the image). <see cref="BakedMegapixels"/>
/// is the highest literal <c>megapixels</c> value among those nodes (null when every one is
/// linked); a workflow exported above 4 MP is the author's statement that its model holds up
/// there, so the megapixel picker offers values up to it.
/// </summary>
public sealed record ComfyUiResolutionSlot(double? BakedMegapixels, bool HasAspectRatio = true);

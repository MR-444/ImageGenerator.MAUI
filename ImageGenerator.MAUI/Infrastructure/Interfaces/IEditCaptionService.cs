namespace ImageGenerator.MAUI.Infrastructure.Interfaces;

/// <summary>
/// Expands a short edit request ("remove the bicycle") into an instruction caption for an image
/// edit, by showing a vision model the input image(s): the request says what changes, the images
/// show everything that has to stay.
/// </summary>
public interface IEditCaptionService
{
    Task<EditCaptionResult> ExpandAsync(EditCaptionRequest request, CancellationToken ct = default);
}

/// <param name="Target">Who to call, with which model, at which address, resolved by the caller.</param>
/// <param name="Base64Images">The input images as the job carries them; the caption calls them
/// "image 1", "image 2", … in this order.</param>
/// <param name="EditRequest">What the user wants changed, in their own words.</param>
public sealed record EditCaptionRequest(
    LlmTarget Target,
    IReadOnlyList<string> Base64Images,
    string EditRequest);

/// <summary>Exactly one of Caption/Error is non-null. Caption is the minified instruction caption JSON.</summary>
public sealed record EditCaptionResult(string? Caption, string? Error)
{
    public static EditCaptionResult Ok(string caption) => new(caption, null);

    public static EditCaptionResult Fail(string error) => new(null, error);
}

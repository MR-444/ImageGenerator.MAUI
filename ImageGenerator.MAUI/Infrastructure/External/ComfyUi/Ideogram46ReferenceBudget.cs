using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;
using Image = SixLabors.ImageSharp.Image;

namespace ImageGenerator.MAUI.Infrastructure.External.ComfyUi;

/// <summary>
/// Keeps the reference images of an Ideogram 4.6 edit inside the reference budget of the
/// ComfyUI-Ideogram46 node pack's conditioning node (ComfyUI before v0.48.0), so the node does not
/// reject the job after the upload. Workflows on the core nodes scale their references themselves.
/// The node snaps every reference to at most 4096×4096 px of area and to multiples of 32 px,
/// counts one token per 32×32 tile, and refuses more than 20480 tokens over all references.
/// Image 1 is the image being edited (it sets the output size and Snapback restores from it), so
/// it is never touched; images 2 and on are scaled down together, by the same factor, until the
/// total fits.
/// </summary>
internal static class Ideogram46ReferenceBudget
{
    internal const int MaxTokens = 20480;
    private const int Tile = 32;
    private const long MaxReferencePixels = 4096L * 4096L;
    private const int MinSide = 256;
    private const string ConditioningClass = "\"Ideogram46Conditioning\"";

    /// <summary>True when the workflow feeds its images into the Ideogram 4.6 conditioning node.</summary>
    internal static bool Applies(string templateJson) =>
        templateJson.Contains(ConditioningClass, StringComparison.Ordinal);

    /// <summary>The tokens one reference costs after the node's own snapping.</summary>
    internal static int Tokens(int width, int height)
    {
        var (w, h) = Snap(width, height);
        return w / Tile * (h / Tile);
    }

    /// <summary>
    /// The size each image must be sent at: null when everything already fits; otherwise image 1
    /// unchanged and the others shrunk to multiples of 32. Error is set when the others would
    /// have to go below the node's 256 px minimum side.
    /// </summary>
    internal static (IReadOnlyList<(int Width, int Height)>? Sizes, string? Error) Plan(
        IReadOnlyList<(int Width, int Height)> sizes)
    {
        var total = sizes.Sum(s => Tokens(s.Width, s.Height));
        if (total <= MaxTokens || sizes.Count < 2) return (null, null);

        var budget = MaxTokens - Tokens(sizes[0].Width, sizes[0].Height);
        var snapped = sizes.Skip(1).Select(s => Snap(s.Width, s.Height)).ToList();
        var others = snapped.Sum(s => s.Width / Tile * (s.Height / Tile));
        var scale = Math.Sqrt(budget / (double)others);

        List<(int Width, int Height)> planned;
        while (true)
        {
            planned = [.. snapped.Select(s => (Fit(s.Width, scale), Fit(s.Height, scale)))];
            if (planned.Sum(s => s.Item1 / Tile * (s.Item2 / Tile)) <= budget) break;
            scale *= 0.97;
        }

        if (planned.Any(s => s.Width < MinSide || s.Height < MinSide))
            return (null,
                $"The {sizes.Count} images need {total} reference tokens, more than the {MaxTokens} the "
                + "model takes, and shrinking images 2 and on to fit would make them smaller than "
                + $"{MinSide} px. Use fewer images or a smaller image 1.");

        return ([sizes[0], .. planned], null);
    }

    /// <summary>
    /// Applies <see cref="Plan"/> to encoded images. Shrunk images are PNG, or JPEG when they came
    /// as JPEG, so a photo does not balloon; Note says what changed.
    /// </summary>
    internal static async Task<(IReadOnlyList<byte[]> Images, string? Note, string? Error)> FitAsync(
        IReadOnlyList<byte[]> images, CancellationToken ct)
    {
        var sizes = new List<(int Width, int Height)>(images.Count);
        foreach (var bytes in images)
        {
            var info = Image.Identify(bytes);
            sizes.Add((info.Width, info.Height));
        }

        var (plan, error) = Plan(sizes);
        if (error is not null) return (images, null, error);
        if (plan is null) return (images, null, null);

        var result = new List<byte[]>(images.Count) { images[0] };
        for (var i = 1; i < images.Count; i++)
        {
            var (width, height) = plan[i];
            using var image = Image.Load(images[i]);
            image.Mutate(x => x.Resize(width, height));
            using var stream = new MemoryStream();
            if (ImagePayloadNormalizer.IsJpeg(images[i]))
                await image.SaveAsync(stream, new JpegEncoder { Quality = 95 }, ct);
            else
                await image.SaveAsync(stream, new PngEncoder(), ct);
            result.Add(stream.ToArray());
        }

        var before = sizes.Sum(s => Tokens(s.Width, s.Height));
        var after = plan.Sum(s => Tokens(s.Width, s.Height));
        var changes = string.Join(", ", Enumerable.Range(1, images.Count - 1)
            .Select(i => $"image {i + 1} {sizes[i].Width}x{sizes[i].Height}->{plan[i].Width}x{plan[i].Height}"));
        return (result, $"reference tokens {before}->{after} (max {MaxTokens}): {changes}", null);
    }

    private static (int Width, int Height) Snap(int width, int height)
    {
        var scale = Math.Min(1.0, Math.Sqrt(MaxReferencePixels / ((double)width * height)));
        return (Math.Max(Tile, (int)(width * scale) / Tile * Tile),
                Math.Max(Tile, (int)(height * scale) / Tile * Tile));
    }

    private static int Fit(int side, double scale) => Math.Max(Tile, (int)(side * scale) / Tile * Tile);
}

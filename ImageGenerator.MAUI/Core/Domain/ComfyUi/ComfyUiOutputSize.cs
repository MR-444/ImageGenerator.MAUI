using System.Globalization;

namespace ImageGenerator.MAUI.Core.Domain.ComfyUi;

/// <summary>
/// How a workflow arrives at its output size: fixed numbers, or a <c>ResolutionSelector</c> whose
/// aspect ratio and megapixels the app may replace.
/// </summary>
/// <param name="Width">Set together with <paramref name="Height"/> when the size is fixed.</param>
/// <param name="AspectRatio">The selector's own ratio label, e.g. "3:4 (Portrait Standard)".</param>
public sealed record ComfyUiOutputSize(
    int? Width, int? Height, string? AspectRatio = null, double? Megapixels = null, int Multiple = 8)
{
    /// <summary>The size in pixels with the app's picks, null for "keep the workflow's own".</summary>
    public (int Width, int Height)? Resolve(string? aspectRatio, double? megapixels)
    {
        var size = Width is { } width && Height is { } height
            ? (width, height)
            : Select(aspectRatio ?? AspectRatio, megapixels ?? Megapixels, Multiple);
        // One latent cell is 16 pixels, and the empty latent drops what is left over.
        return size is { } s && s.Item1 >= LatentCell && s.Item2 >= LatentCell
            ? (s.Item1 / LatentCell * LatentCell, s.Item2 / LatentCell * LatentCell)
            : null;
    }

    private const int LatentCell = 16;

    /// <summary>
    /// ComfyUI's ResolutionSelector. Python's <c>round</c> and <see cref="Math.Round(double)"/> both
    /// round halves to even, so the results are the same.
    /// </summary>
    internal static (int Width, int Height)? Select(string? aspectRatio, double? megapixels, int multiple)
    {
        var ratio = (aspectRatio ?? string.Empty).Split(' ')[0].Split(':');
        if (ratio.Length != 2
            || !int.TryParse(ratio[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
            || !int.TryParse(ratio[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || w <= 0 || h <= 0 || multiple <= 0 || megapixels is not > 0)
            return null;

        var scale = Math.Sqrt(megapixels.Value * 1024 * 1024 / (w * h));
        return ((int)Math.Round(w * scale / multiple) * multiple, (int)Math.Round(h * scale / multiple) * multiple);
    }
}

/// <summary>What the app needs to know about a MOSS-Image workflow.</summary>
/// <param name="Size">Null when the graph computes its size in a way the app cannot follow.</param>
public sealed record ComfyUiMossSlot(ComfyUiOutputSize? Size);

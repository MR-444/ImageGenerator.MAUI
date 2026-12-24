using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageGenerator.MAUI.Tests.TestSupport;

/// <summary>Generated pictures for the imaging tests; seeded, so every run sees the same bytes.</summary>
internal static class TestImages
{
    public static byte[] Encode(Action<Image<Rgba32>, MemoryStream> save)
    {
        using var image = new Image<Rgba32>(2, 2);
        using var ms = new MemoryStream();
        save(image, ms);
        return ms.ToArray();
    }

    public static bool IsJpeg(byte[]? bytes) =>
        bytes is { Length: > 3 } && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    public static bool IsPng(byte[]? bytes) =>
        bytes is { Length: > 4 } && bytes.Take(4).SequenceEqual([(byte)0x89, (byte)'P', (byte)'N', (byte)'G']);

    /// <summary>
    /// Photographic content: smooth colour with grain, so PNG pays for every pixel while JPEG's
    /// DCT does not, which is the difference the byte budgets are written against.
    /// </summary>
    public static byte[] Photograph(int width, int height, int grain, int seed)
    {
        using var image = PhotographImage(width, height, grain, seed);
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    /// <summary>The same picture as <see cref="Photograph"/>, as a camera would save it.</summary>
    public static byte[] PhotographJpeg(int width, int height, int grain, int seed)
    {
        using var image = PhotographImage(width, height, grain, seed);
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms, new JpegEncoder { Quality = 90 });
        return ms.ToArray();
    }

    /// <summary>Incompressible opaque pixels: noise, so a byte budget actually binds.</summary>
    public static byte[] Noise(int width, int height, int seed)
    {
        var random = new Random(seed);
        using var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] = new Rgba32(
                        (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), byte.MaxValue);
                }
            }
        });
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static Image<Rgba32> PhotographImage(int width, int height, int grain, int seed)
    {
        var random = new Random(seed);
        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    var grainOffset = random.Next(-grain, grain + 1);
                    row[x] = new Rgba32(
                        (byte)Math.Clamp((x * 255 / width) + grainOffset, 0, 255),
                        (byte)Math.Clamp((y * 255 / accessor.Height) + grainOffset, 0, 255),
                        (byte)Math.Clamp(((x + y) * 255 / (width + accessor.Height)) + grainOffset, 0, 255),
                        byte.MaxValue);
                }
            }
        });
        return image;
    }
}

using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using static ImageGenerator.MAUI.Tests.TestSupport.TestImages;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Imaging;

/// <summary>
/// The shared shrink-what-leaves-the-app rule for formats: pass through what is already fine, transcode
/// what is not, refuse what cannot be read. Sizes and byte budgets are in
/// <see cref="ImagePayloadNormalizerBudgetTests"/> and <see cref="ImagePayloadNormalizerComfyUiTests"/>;
/// they encode large images, and xUnit only runs separate classes in parallel.
/// </summary>
public class ImagePayloadNormalizerTests
{
    private static readonly ImagePayloadLimits Vision = ImagePayloadLimits.Vision;

    [Fact]
    public void Png_PassesThroughByteIdentical()
    {
        var png = Encode((i, ms) => i.SaveAsPng(ms));

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(png, Vision);

        error.Should().BeNull();
        note.Should().BeNull("nothing was done to it");
        bytes.Should().BeSameAs(png, "a payload inside the budgets is passed through, not re-encoded");
    }

    [Fact]
    public void Jpeg_PassesThroughByteIdentical()
    {
        // Covers ".jfif" too: JFIF is plain JPEG bytes under a different extension, and the
        // normalizer sniffs bytes, never names.
        var jpeg = Encode((i, ms) => i.SaveAsJpeg(ms));

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(jpeg, Vision);

        error.Should().BeNull();
        note.Should().BeNull();
        bytes.Should().BeSameAs(jpeg);
    }

    [Fact]
    public void DestinationReadingMoreFormats_StillGetsAnUnreadableSmallFile()
    {
        // CivitAI decodes things this app cannot, and rejecting a 400 KB file it would happily
        // accept would be the app inventing a limitation. Only an oversize unreadable file is
        // refused, because reading it is the only way to shrink it.
        var notQuiteAnImage = new byte[64];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(notQuiteAnImage, 0);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(notQuiteAnImage, ImagePayloadLimits.CivitAiUpload);

        error.Should().BeNull();
        bytes.Should().BeSameAs(notQuiteAnImage);

        var (_, _, visionError) = ImagePayloadNormalizer.Prepare(notQuiteAnImage, Vision);
        visionError.Should().Contain("Unsupported image format",
            "but Ollama takes nothing else, so it is refused there at once");
    }

    [Fact]
    public void CorruptPayloadWithValidSignature_IsRefusedEvenWithoutDimensionCap()
    {
        var notQuiteAnImage = new byte[64];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(notQuiteAnImage, 0);
        var noDimensionCapKnownFormat = new ImagePayloadLimits(
            MaxBytes: 1024 * 1024, MaxDimension: null, RequiresKnownFormat: true);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(notQuiteAnImage, noDimensionCapKnownFormat);

        bytes.Should().BeNull();
        error.Should().Contain("Unsupported image format");
    }

    [Fact]
    public void Webp_IsTranscodedToPng()
    {
        var webp = Encode((i, ms) => i.SaveAsWebp(ms));

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(webp, Vision);

        error.Should().BeNull();
        IsPng(bytes).Should().BeTrue("Ollama only decodes JPEG and PNG");
    }

    [Fact]
    public void Bmp_IsTranscodedToJpeg()
    {
        // BMP carries no alpha at all, so there is nothing to protect and JPEG is the honest
        // answer — which is also why the format alone never decides, the pixels do.
        var bmp = Encode((i, ms) => i.SaveAsBmp(ms));

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(bmp, Vision);

        error.Should().BeNull();
        IsJpeg(bytes).Should().BeTrue();
    }

    [Fact]
    public void AnimatedGif_IsReducedToFirstFrame()
    {
        using var gif = new Image<Rgba32>(8, 8, new Rgba32(255, 0, 0));
        using var frame2 = new Image<Rgba32>(8, 8, new Rgba32(0, 0, 255));
        gif.Frames.AddFrame(frame2.Frames.RootFrame);
        using var ms = new MemoryStream();
        gif.SaveAsGif(ms);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(ms.ToArray(), Vision);

        error.Should().BeNull();
        using var result = SixLabors.ImageSharp.Image.Load(bytes!);
        result.Frames.Count.Should().Be(1);
    }

    [Fact]
    public void SmallFile_IsNeverGrownToTheCap()
    {
        // A 2×2 WebP needs a new container, not an upscale. Growing whatever fits under the cap to
        // the cap is what ImageSharp's Max mode does by default, and it would send a hosted model
        // a quarter of a million times the pixels it was asked about, billed as tokens.
        var webp = Encode((i, ms) => i.SaveAsWebp(ms));

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(webp, Vision);

        error.Should().BeNull();
        using var result = SixLabors.ImageSharp.Image.Load(bytes!);
        result.Width.Should().Be(2);
        result.Height.Should().Be(2);
        note.Should().NotContain("×");
    }

    [Fact]
    public void TransparentSource_KeepsItsAlphaInsteadOfLosingItToAJpeg()
    {
        using var image = new Image<Rgba32>(1600, 1200);
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(ms.ToArray(), Vision);

        error.Should().BeNull();
        note.Should().Contain("PNG");
        using var result = SixLabors.ImageSharp.Image.Load<Rgba32>(bytes!);
        result.Frames.RootFrame[0, 0].A.Should().Be(0, "flattening onto black invents pixels");
    }

    [Fact]
    public void PartialAlphaPixel_KeepsPngInsteadOfDroppingTransparency()
    {
        // Partial alpha, not just fully transparent: a JPEG encoder flattening a half-visible pixel
        // onto black invents pixels the user never had, so the decision reads the pixels and stops
        // at the first one below full opacity. The soft corner is a region rather than a lone pixel
        // because ImageSharp's lossy WebP encoder throws the alpha plane away for a nearly-opaque
        // image (its output here decodes as plain RGB even in libwebp), and a single pixel would
        // have this test assert on transparency no encoder ever wrote.
        using var image = new Image<Rgba32>(20, 20, new Rgba32(255, 255, 255, 255));
        image.ProcessPixelRows(accessor =>
        {
            for (var y = accessor.Height - 6; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = row.Length - 6; x < row.Length; x++)
                {
                    row[x] = new Rgba32(100, 150, 200, 128);
                }
            }
        });
        using var ms = new MemoryStream();
        image.SaveAsWebp(ms);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(ms.ToArray(), Vision);

        error.Should().BeNull();
        note.Should().Contain("PNG");
        IsPng(bytes).Should().BeTrue();
        using var result = SixLabors.ImageSharp.Image.Load<Rgba32>(bytes!);
        result.Frames.RootFrame[19, 19].A.Should().BeLessThan(byte.MaxValue);
    }

    [Fact]
    public void OpaqueSource_BecomesJpeg()
    {
        using var image = new Image<Rgba32>(1600, 1200, new Rgba32(255, 255, 255));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(ms.ToArray(), Vision);

        error.Should().BeNull();
        note.Should().Contain("JPEG");
        bytes!.Take(3).Should().Equal(0xFF, 0xD8, 0xFF);
    }

    [Fact]
    public async Task PrepareBase64Async_AcceptsPlainBase64AndDataUris_AndRefusesBadBase64()
    {
        var png = Encode((i, ms) => i.SaveAsPng(ms));
        var base64 = Convert.ToBase64String(png);

        (await ImagePayloadNormalizer.PrepareBase64Async(base64, Vision)).Bytes.Should().Equal(png);
        (await ImagePayloadNormalizer.PrepareBase64Async("data:image/png;base64," + base64, Vision))
            .Bytes.Should().Equal(png);

        var bad = await ImagePayloadNormalizer.PrepareBase64Async("not base64!", Vision);
        bad.Bytes.Should().BeNull();
        bad.Error.Should().Contain("base64");
    }

    [Fact]
    public void ExifOrientation_IsBakedInAndTheTagsAreDropped_EvenWhenInsideBudgets()
    {
        // A phone photo is sideways in pixels and upright only in its EXIF tag. Even when its file
        // size and dimensions already fit the budgets, endpoints that ignore EXIF tags would see
        // a sideways photo — and receive the GPS coordinates in the same profile.
        using var image = new Image<Rgba32>(100, 50, new Rgba32(255, 255, 255));
        var exif = new ExifProfile();
        // Orientation 8 ("left-top"): the pixels are stored on their side, and only this tag says so.
        exif.SetValue(ExifTag.Orientation, (ushort)8);
        image.Metadata.ExifProfile = exif;
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(
            ms.ToArray(), new ImagePayloadLimits(MaxBytes: 64 * 1024, MaxDimension: 200));

        error.Should().BeNull();
        note.Should().NotContain("×", "the image was already 50×100 visually, only rotated in-place");
        using var result = SixLabors.ImageSharp.Image.Load(bytes!);
        result.Width.Should().Be(50);
        result.Height.Should().Be(100,
            "LeftTop is a quarter turn the EXIF tag had merely asked for, and the pixels now obey it");
        result.Metadata.ExifProfile.Should().BeNull("GPS and device details stay at home");
    }

    [Fact]
    public async Task PrepareAsync_RespectsCancellation()
    {
        var png = Encode((i, ms) => i.SaveAsPng(ms));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var token = cts.Token;

        await FluentActions
            .Awaiting(() => ImagePayloadNormalizer.PrepareAsync(png, Vision, token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void UndecodableBytes_ReturnAUserFacingError()
    {
        var (bytes, _, error) = ImagePayloadNormalizer.Prepare([1, 2, 3, 4], Vision);

        bytes.Should().BeNull();
        error.Should().Contain("Unsupported image format");
    }

    [Fact]
    public void EmptyBytes_ReturnAnError()
    {
        var (bytes, _, error) = ImagePayloadNormalizer.Prepare([], Vision);

        bytes.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }
}

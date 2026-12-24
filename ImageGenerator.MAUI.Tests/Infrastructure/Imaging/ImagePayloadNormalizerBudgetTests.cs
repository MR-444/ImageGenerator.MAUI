using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static ImageGenerator.MAUI.Tests.TestSupport.TestImages;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Imaging;

/// <summary>
/// Pixel caps and byte budgets, tested one at a time: Vision for the pixel cap, CivitAI's for bytes only,
/// because the numbers are the only thing that differs between destinations.
/// </summary>
public class ImagePayloadNormalizerBudgetTests
{
    private static readonly ImagePayloadLimits Vision = ImagePayloadLimits.Vision;

    [Fact]
    public void JpegWithinDimensionCap_ButOverTheByteBudget_IsReEncoded()
    {
        // 800×800 is inside every dimension this app caps at, and a grainy photograph is the file
        // type that grows absurdly as PNG while JPEG shrugs it off — what the byte budget is for.
        var photo = Photograph(800, 800, grain: 12, seed: 7);
        photo.Length.Should().BeGreaterThan(400 * 1024, "the case under test is a file over its budget");
        var limits = Vision with { MaxBytes = 400 * 1024 };

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(photo, limits);

        error.Should().BeNull($"an 800×800 photograph fits 400 KB once it stops being a PNG: {error}");
        bytes!.Length.Should().BeLessThan(photo.Length);
        bytes.Length.Should().BeLessThanOrEqualTo(limits.MaxBytes);
        note.Should().NotBeNull().And.Contain("→");
    }

    [Fact]
    public void OversizedPng_IsDownscaledToMaxDimension()
    {
        using var image = new Image<Rgba32>(2000, 1000, new Rgba32(255, 255, 255));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        var original = ms.ToArray();

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(original, Vision);

        error.Should().BeNull();
        bytes.Should().NotBeNull();
        bytes.Should().NotBeSameAs(original, "an oversized image has to be re-encoded, not passed through");

        using var resultImage = SixLabors.ImageSharp.Image.Load(bytes);
        resultImage.Width.Should().Be(Vision.MaxDimension!.Value);
        resultImage.Height.Should().Be(512); // Proportional: 1000 * (1024 / 2000) = 512
    }

    [Fact]
    public void OversizedJpeg_IsDownscaledToMaxDimension()
    {
        using var image = new Image<Rgba32>(1000, 2000, new Rgba32(255, 255, 255));
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms);
        var original = ms.ToArray();

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(original, Vision);

        error.Should().BeNull();
        bytes.Should().NotBeNull();
        bytes.Should().NotBeSameAs(original);

        using var resultImage = SixLabors.ImageSharp.Image.Load(bytes);
        resultImage.Width.Should().Be(512);
        resultImage.Height.Should().Be(Vision.MaxDimension!.Value);
    }

    [Fact]
    public void ModelInputBudget_DownscalesLargePhotoTo2048AndFitsUnder2Mb()
    {
        var largePhoto = Photograph(3000, 2000, grain: 10, seed: 9);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(largePhoto, ImagePayloadLimits.ModelInput);

        error.Should().BeNull();
        bytes!.Length.Should().BeLessThanOrEqualTo(ImagePayloadLimits.ModelInput.MaxBytes);
        note.Should().Contain("3000×2000 → 2048×1365");
        using var result = SixLabors.ImageSharp.Image.Load(bytes);
        result.Width.Should().Be(2048);
    }

    [Fact]
    public void OversizedAndNoisy_StepsDownUntilTheBudgetIsMet()
    {
        // 2600×2600 noise: over the cap, and over the budget on every rung until the smallest —
        // so this is the ladder stepping, not the first attempt happening to land.
        var noisy = Noise(2600, 2600, seed: 11);
        var limits = new ImagePayloadLimits(MaxBytes: 800 * 1024, MaxDimension: 2000);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(noisy, limits);

        error.Should().BeNull();
        using var result = SixLabors.ImageSharp.Image.Load(bytes!);
        result.Width.Should().Be(768, "the budget only becomes reachable at the smallest step");
        bytes!.Length.Should().BeLessThanOrEqualTo(limits.MaxBytes);
    }

    [Fact]
    public void CivitAiUploadBudget_KeepsEveryPixel()
    {
        // CivitAI's rule: the resolution is the point of the file, only its size may change. The
        // budget is widened here to what one 2600×2600 noise file needs; the posting service tests
        // carry the real 10 MiB figure against a realistic upscaled render.
        var limits = ImagePayloadLimits.CivitAiUpload with { MaxBytes = 20 * 1024 * 1024 };
        var original = Noise(2600, 2600, seed: 5);
        original.Length.Should().BeGreaterThan(limits.MaxBytes, "the case under test is an upload over its cap");

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(original, limits);

        error.Should().BeNull();
        bytes!.Length.Should().BeLessThan(limits.MaxBytes);
        using var result = SixLabors.ImageSharp.Image.Load(bytes);
        result.Width.Should().Be(2600);
        result.Height.Should().Be(2600);
    }

    [Fact]
    public void OverBudgetAndRefusingToShrink_ReportsItInWords()
    {
        var original = Noise(600, 600, seed: 3);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(original, new ImagePayloadLimits(MaxBytes: 1024));

        bytes.Should().BeNull();
        error.Should().NotBeNull()
            .And.Contain("KB", "the report names both sizes so the user knows how far off it is");
    }

    [Fact]
    public void Note_NamesTheSizeActuallyGoingOut()
    {
        var original = Photograph(2000, 1000, grain: 12, seed: 4);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(original, Vision);

        error.Should().BeNull();
        using var result = SixLabors.ImageSharp.Image.Load(bytes!);
        note.Should().Contain("2000×1000 →").And.Contain($"{result.Width}×{result.Height}",
            "what the user reads has to be the picture that leaves");

        var (_, containerOnlyNote, _) = ImagePayloadNormalizer.Prepare(Encode((i, ms) => i.SaveAsBmp(ms)), Vision);
        containerOnlyNote.Should().NotContain("×", "nothing was resized, only the container changed");
    }
}

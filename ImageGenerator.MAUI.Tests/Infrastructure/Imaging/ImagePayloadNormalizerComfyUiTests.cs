using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static ImageGenerator.MAUI.Tests.TestSupport.TestImages;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Imaging;

/// <summary>
/// ComfyUI input keeps pixels and quality where a hosted model's budget would shrink them.
/// </summary>
public class ImagePayloadNormalizerComfyUiTests
{
    [Fact]
    public void ComfyUiInput_PassesA2512PngThroughByteIdentical_WhereModelInputShrinksIt()
    {
        var png = Photograph(2512, 1680, grain: 10, seed: 21);

        var comfy = ImagePayloadNormalizer.Prepare(png, ImagePayloadLimits.ComfyUiInput);
        var hosted = ImagePayloadNormalizer.Prepare(png, ImagePayloadLimits.ModelInput);

        comfy.Error.Should().BeNull();
        comfy.Note.Should().BeNull();
        comfy.Bytes.Should().BeSameAs(png, "an edit renders at its input's size, so every pixel counts");

        hosted.Error.Should().BeNull();
        hosted.Bytes!.Length.Should().BeLessThanOrEqualTo(ImagePayloadLimits.ModelInput.MaxBytes);
        using var sent = SixLabors.ImageSharp.Image.Load(hosted.Bytes);
        Math.Max(sent.Width, sent.Height).Should().Be(2048);
    }

    [Fact]
    public void ComfyUiInput_ShrinksA6000x4000JpegTo4096_AsJpeg_WhereModelInputUses2048()
    {
        var jpeg = PhotographJpeg(6000, 4000, grain: 6, seed: 22);

        var comfy = ImagePayloadNormalizer.Prepare(jpeg, ImagePayloadLimits.ComfyUiInput);
        var hosted = ImagePayloadNormalizer.Prepare(jpeg, ImagePayloadLimits.ModelInput);

        comfy.Error.Should().BeNull();
        IsJpeg(comfy.Bytes).Should().BeTrue();
        comfy.Note.Should().Contain("6000×4000 → 4096×2731").And.EndWith("JPEG");
        using (var sent = SixLabors.ImageSharp.Image.Load(comfy.Bytes!))
        {
            sent.Width.Should().Be(4096);
            sent.Height.Should().Be(2731);
        }

        hosted.Error.Should().BeNull();
        hosted.Bytes!.Length.Should().BeLessThanOrEqualTo(ImagePayloadLimits.ModelInput.MaxBytes);
        using (var sent = SixLabors.ImageSharp.Image.Load(hosted.Bytes))
        {
            sent.Width.Should().Be(2048);
        }
    }

    [Fact]
    public void ComfyUiInput_KeepsAnOpaquePngLossless_WhenItMustShrink()
    {
        var png = Photograph(5000, 2000, grain: 4, seed: 23);

        var (bytes, note, error) = ImagePayloadNormalizer.Prepare(png, ImagePayloadLimits.ComfyUiInput);

        error.Should().BeNull();
        IsPng(bytes).Should().BeTrue("a lossless source must not pick up JPEG artefacts on the way to ComfyUI");
        note.Should().Contain("5000×2000 → 4096×1638").And.EndWith("PNG");

        var (hostedBytes, _, _) = ImagePayloadNormalizer.Prepare(png, ImagePayloadLimits.ModelInput);
        IsJpeg(hostedBytes).Should().BeTrue("a hosted model's byte budget still wants an opaque image as JPEG");
    }

    [Fact]
    public void ComfyUiInput_TurnsAWebpIntoPng()
    {
        using var image = new Image<Rgba32>(64, 48, new Rgba32(10, 120, 200));
        using var ms = new MemoryStream();
        image.SaveAsWebp(ms);

        var (bytes, _, error) = ImagePayloadNormalizer.Prepare(ms.ToArray(), ImagePayloadLimits.ComfyUiInput);

        error.Should().BeNull();
        IsPng(bytes).Should().BeTrue();
    }
}

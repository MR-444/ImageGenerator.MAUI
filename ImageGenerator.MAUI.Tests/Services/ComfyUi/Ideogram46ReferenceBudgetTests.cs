using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External.ComfyUi;
using ImageGenerator.MAUI.Infrastructure.Imaging;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageGenerator.MAUI.Tests.Services.ComfyUi;

public class Ideogram46ReferenceBudgetTests
{
    [Theory]
    [InlineData(1024, 1024, 1024)]
    [InlineData(2512, 1680, 78 * 52)]
    [InlineData(4096, 4096, 16384)]
    [InlineData(8192, 8192, 16384)] // the node scales anything above 4096² of area down first
    public void Tokens_MatchTheNodesSnapping(int width, int height, int expected) =>
        Ideogram46ReferenceBudget.Tokens(width, height).Should().Be(expected);

    [Fact]
    public void Applies_OnlyToWorkflowsWithTheConditioningNode()
    {
        Ideogram46ReferenceBudget.Applies("""{ "5": { "class_type": "Ideogram46Conditioning" } }""").Should().BeTrue();
        Ideogram46ReferenceBudget.Applies("""{ "5": { "class_type": "KSampler" } }""").Should().BeFalse();
    }

    [Fact]
    public void Plan_WhenEverythingFits_ChangesNothing()
    {
        var (sizes, error) = Ideogram46ReferenceBudget.Plan([(2512, 1680), (2048, 2048), (2048, 2048)]);

        sizes.Should().BeNull();
        error.Should().BeNull();
    }

    [Fact]
    public void Plan_OverTheBudget_KeepsImage1AndShrinksTheOthersTogether()
    {
        (int, int)[] input = [(4096, 4096), (3000, 2000), (2000, 3000), (1600, 1600)];

        var (sizes, error) = Ideogram46ReferenceBudget.Plan(input);

        error.Should().BeNull();
        sizes![0].Should().Be((4096, 4096), "image 1 is the image being edited");
        sizes.Skip(1).Should().OnlyContain(s => s.Width % 32 == 0 && s.Height % 32 == 0);
        sizes.Sum(s => Ideogram46ReferenceBudget.Tokens(s.Width, s.Height))
            .Should().BeLessThanOrEqualTo(Ideogram46ReferenceBudget.MaxTokens);
        // One factor for all of them: the landscape and the portrait image stay mirror images.
        sizes[1].Should().Be((sizes[2].Height, sizes[2].Width));
        sizes[1].Width.Should().BeGreaterThan(sizes[1].Height);
    }

    [Fact]
    public void Plan_WhenTheOthersWouldGoBelowTheMinimumSide_ReportsIt()
    {
        List<(int, int)> input = [(4096, 4096), .. Enumerable.Repeat((6144, 1024), 16)];

        var (sizes, error) = Ideogram46ReferenceBudget.Plan(input);

        sizes.Should().BeNull();
        error.Should().Contain("Use fewer images");
    }

    [Fact]
    public async Task FitAsync_ResizesTheOthers_KeepsImage1ByteIdentical_AndJpegStaysJpeg()
    {
        var first = Encode(4096, 4096, jpeg: false);
        var second = Encode(3000, 2000, jpeg: true);

        var (images, note, error) = await Ideogram46ReferenceBudget.FitAsync([first, second], CancellationToken.None);

        error.Should().BeNull();
        images[0].Should().BeSameAs(first);
        ImagePayloadNormalizer.IsJpeg(images[1]).Should().BeTrue();
        var info = SixLabors.ImageSharp.Image.Identify(images[1]);
        (Ideogram46ReferenceBudget.Tokens(4096, 4096) + Ideogram46ReferenceBudget.Tokens(info.Width, info.Height))
            .Should().BeLessThanOrEqualTo(Ideogram46ReferenceBudget.MaxTokens);
        note.Should().Contain("image 2 3000x2000->");
    }

    private static byte[] Encode(int width, int height, bool jpeg)
    {
        using var image = new SixLabors.ImageSharp.Image<Rgb24>(width, height, new Rgb24(40, 90, 160));
        using var stream = new MemoryStream();
        if (jpeg) image.Save(stream, new JpegEncoder());
        else image.Save(stream, new PngEncoder());
        return stream.ToArray();
    }
}

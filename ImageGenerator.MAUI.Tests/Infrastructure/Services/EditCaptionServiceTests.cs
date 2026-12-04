using System.Text;
using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.External.Vision;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

public sealed class EditCaptionServiceTests : IDisposable
{
    private const string Caption =
        """{"instruction_caption":{"high_level_instruction":"Image 1 without the bicycle","content_change_instructions":[{"type":"object_remove","desc":"Remove the red bicycle in image 1."}],"content_that_stay_the_same":[],"style_change_instructions":[],"style_that_stay_the_same":[]}}""";

    private static readonly LlmTarget LocalTarget = new(ModelProvider.Local, "qwen3-vl:32b", "http://gpu-box:11434");

    private readonly string _promptDirectory =
        Path.Combine(Path.GetTempPath(), "imggen-edit-caption-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<VisionChatRequest> _sent = [];
    private string _reply = """{"target_canvas":{"aspect_ratio":"157:105"},""" + Caption[1..];

    public void Dispose()
    {
        try { Directory.Delete(_promptDirectory, recursive: true); } catch { /* best effort */ }
    }

    private EditCaptionService CreateSut(IOpenRouterTokenStore? tokenStore = null) => new(
        NullLogger<EditCaptionService>.Instance,
        (request, _) =>
        {
            _sent.Add(request);
            return Task.FromResult(_reply);
        },
        tokenStore,
        _promptDirectory,
        _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("BUNDLED SYSTEM PROMPT"))));

    private static string Png(int width, int height)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(120, 30, 30));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return Convert.ToBase64String(ms.ToArray());
    }

    [Fact]
    public async Task ExpandAsync_SendsImagesThenRatiosAndRequest_InIdeogramsLayout()
    {
        var result = await CreateSut().ExpandAsync(
            new EditCaptionRequest(LocalTarget, [Png(2512, 1680)], "  remove the bicycle "));

        result.Caption.Should().Be(Caption, "target_canvas is dropped; the output size comes from the input image");
        var sent = _sent.Should().ContainSingle().Subject;
        sent.Provider.Should().Be(ModelProvider.Local);
        sent.ModelId.Should().Be("qwen3-vl:32b");
        sent.BaseUrlOrApiKey.Should().Be("http://gpu-box:11434");
        sent.SystemPrompt.Should().Be("BUNDLED SYSTEM PROMPT");
        sent.UserText.Should().Be(
            "REFERENCE IMAGE ASPECT RATIOS:\n  image 1: 157:105\n\nUSER PROMPT:\nremove the bicycle");
        sent.Options.Should().Be(EditCaptionService.Options);
        sent.Options.NumCtx.Should().BeGreaterThanOrEqualTo(16384, "the system prompt alone is ~6.5k tokens");
        sent.Options.JsonReply.Should().BeTrue();

        using var shown = SixLabors.ImageSharp.Image.Load(Convert.FromBase64String(sent.Base64Images.Single()));
        Math.Max(shown.Width, shown.Height).Should().Be(1024, "the model sees a 1024 px copy, like Ideogram's pipeline");
    }

    [Fact]
    public async Task ExpandAsync_NumbersSeveralImagesInOrder()
    {
        await CreateSut().ExpandAsync(
            new EditCaptionRequest(LocalTarget, [Png(300, 200), Png(100, 100)], "put the cat from image 2 on the bench"));

        _sent.Single().UserText.Should().StartWith(
            "REFERENCE IMAGE ASPECT RATIOS:\n  image 1: 3:2\n  image 2: 1:1\n\nUSER PROMPT:\n");
        _sent.Single().Base64Images.Should().HaveCount(2);
    }

    [Fact]
    public async Task ExpandAsync_UsesTheOverrideFile_WhenPresent()
    {
        Directory.CreateDirectory(_promptDirectory);
        await File.WriteAllTextAsync(Path.Combine(_promptDirectory, "edit-instruction-caption.md"), "MY PROMPT");

        await CreateSut().ExpandAsync(new EditCaptionRequest(LocalTarget, [Png(10, 10)], "x"));

        _sent.Single().SystemPrompt.Should().Be("MY PROMPT");
    }

    [Fact]
    public async Task ExpandAsync_OpenRouter_SendsTheKeyAsCredential()
    {
        var tokens = new Mock<IOpenRouterTokenStore>();
        tokens.Setup(t => t.LoadAsync()).ReturnsAsync("sk-or-test");

        var result = await CreateSut(tokens.Object).ExpandAsync(new EditCaptionRequest(
            new LlmTarget(ModelProvider.OpenRouter, "google/some-vision", string.Empty), [Png(10, 10)], "x"));

        result.Error.Should().BeNull();
        _sent.Single().BaseUrlOrApiKey.Should().Be("sk-or-test");
    }

    [Fact]
    public async Task ExpandAsync_OpenRouterWithoutKey_FailsWithoutACall()
    {
        var result = await CreateSut(new Mock<IOpenRouterTokenStore>().Object).ExpandAsync(new EditCaptionRequest(
            new LlmTarget(ModelProvider.OpenRouter, "google/some-vision", string.Empty), [Png(10, 10)], "x"));

        result.Caption.Should().BeNull();
        _sent.Should().BeEmpty();
    }

    public static TheoryData<EditCaptionRequest, string> Refusals => new()
    {
        { new EditCaptionRequest(LocalTarget, [Png(10, 10)], "   "), "prompt box" },
        { new EditCaptionRequest(LocalTarget, [], "x"), "Input Image card" },
        { new EditCaptionRequest(new LlmTarget(ModelProvider.Anthropic, "claude", ""), [Png(10, 10)], "x"), "cannot look at images" },
        { new EditCaptionRequest(LocalTarget with { ModelId = "" }, [Png(10, 10)], "x"), "edit helper row" },
        { new EditCaptionRequest(LocalTarget, [Convert.ToBase64String(new byte[] { 1, 2, 3 })], "x"), "Input image 1" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ExpandAsync_RefusesBeforeCallingTheModel(EditCaptionRequest request, string reason)
    {
        var result = await CreateSut().ExpandAsync(request);

        result.Caption.Should().BeNull();
        result.Error.Should().Contain(reason);
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task ExpandAsync_AReplyThatBreaksTheSchema_IsAnErrorNamingTheModel()
    {
        _reply = """{"instruction_caption":{"high_level_instruction":"x"}}""";

        var result = await CreateSut().ExpandAsync(new EditCaptionRequest(LocalTarget, [Png(10, 10)], "x"));

        result.Caption.Should().BeNull();
        result.Error.Should().Contain("qwen3-vl:32b").And.Contain("must exist");
    }

    [Theory]
    [InlineData(2512, 1680, "157:105")]
    [InlineData(1024, 1024, "1:1")]
    [InlineData(1920, 1080, "16:9")]
    public void AspectRatio_IsReducedNotRounded(int width, int height, string expected)
    {
        EditCaptionService.AspectRatio(width, height).Should().Be(expected);
    }
}

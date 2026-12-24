using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;

namespace ImageGenerator.MAUI.Tests.Core.Domain.ComfyUi;

/// <summary>What the app does with the MOSS sample workflow shipped in comfy-workflows/.</summary>
public class MossSampleWorkflowTests
{
    private static readonly string Sample =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "moss_image_t2i-Sample.json"));

    private static readonly string Layout = MossLayoutSerializer.Serialize(new MossLayout
    {
        Caption = "A poster", Items = [new MossItem { Caption = "a", Bbox = [0, 0, 1000, 500] }]
    });

    private static JsonNode Patch(string template, string prompt, bool json = true, string? ratio = null, double? mp = null) =>
        JsonNode.Parse(ComfyUiWorkflowPatcher.Patch(template, new ComfyUiRequest("moss", prompt, json, 1, ratio, mp)).GraphJson)!;

    private static string TextOf(JsonNode graph, string node) => graph[node]!["inputs"]!["text"]!.ToString();

    private static string BoxOf(JsonNode graph) =>
        string.Join(",", JsonNode.Parse(TextOf(graph, "18_4"))!["items"]![0]!["bbox"]!.AsArray());

    [Fact]
    public void Sample_IsRecognized_WithItsOutputSize()
    {
        ComfyUiWorkflowPatcher.FindMossSlot(Sample)!.Size!.Resolve(null, null).Should().Be((1088, 1456));
        ComfyUiWorkflowPatcher.FindMossSlot(Sample.Replace("moss_image\"", "krea2\"")).Should().BeNull();
        ComfyUiWorkflowPatcher.FindMossSlot("nonsense").Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Layout_GoesIntoThePositivePrompt_InPixelsOfThisRequest(bool json)
    {
        var own = Patch(Sample, Layout, json);
        BoxOf(own).Should().Be("-728,-544,728,0");
        TextOf(own, "18_5").Should().BeEmpty("the negative prompt is not the app's");

        BoxOf(Patch(Sample, Layout, json, "1:1 (Square)", 1.0)).Should().Be("-512,-512,512,0");
    }

    [Fact]
    public void PositiveInput_DecidesTheTarget_NotTheNodeOrder()
    {
        var swapped = Sample.Replace("\"18_4\"", "\"tmp\"").Replace("\"18_5\"", "\"18_4\"").Replace("\"tmp\"", "\"18_5\"");
        TextOf(Patch(swapped, "a fox", json: false), "18_5").Should().Be("a fox");
        TextOf(Patch(swapped, "a fox", json: false), "18_4").Should().BeEmpty();
    }

    [Fact]
    public void WiredText_IsReplacedByALayout()
    {
        var root = JsonNode.Parse(Sample)!;
        root["18_4"]!["inputs"]!["text"] = new JsonArray("50", 0);
        root["50"] = JsonNode.Parse("{\"class_type\":\"MOSSImageLayoutPrompt\",\"inputs\":{\"prompt\":\"x\"}}");
        BoxOf(Patch(root.ToJsonString(), Layout)).Should().Be("-728,-544,728,0");

        var plain = Patch(root.ToJsonString(), "a fox", json: false);
        plain["18_4"]!["inputs"]!["text"].Should().BeOfType<JsonArray>("the workflow writes its own prompt");
        TextOf(plain, "18_5").Should().BeEmpty();
    }

    [Fact]
    public void FixedLatentSize_IsUsed_AndAnUnknownOneIsRefused()
    {
        var root = JsonNode.Parse(Sample)!;
        var latent = root["18_6"]!["inputs"]!;
        (latent["width"], latent["height"]) = (640, 480);
        BoxOf(Patch(root.ToJsonString(), Layout, ratio: "1:1 (Square)")).Should().Be("-240,-320,240,0");

        latent["width"] = new JsonArray("99", 0);
        FluentActions.Invoking(() => Patch(root.ToJsonString(), Layout))
            .Should().Throw<InvalidOperationException>().WithMessage("*output size*");
        TextOf(Patch(root.ToJsonString(), "a fox", json: false), "18_4").Should().Be("a fox");
    }

    [Fact]
    public void LinkedMegapixels_AreNotGuessed()
    {
        var root = JsonNode.Parse(Sample)!;
        root["19"]!["inputs"]!["megapixels"] = new JsonArray("60", 0);
        root["60"] = JsonNode.Parse("{\"class_type\":\"PrimitiveFloat\",\"inputs\":{\"value\":2.0}}");
        FluentActions.Invoking(() => Patch(root.ToJsonString(), Layout, mp: 1.0))
            .Should().Throw<InvalidOperationException>().WithMessage("*output size*");
    }

    [Fact]
    public void WrongFormat_IsRefusedBothWays()
    {
        var ideogram = V4JsonPromptSerializer.Serialize(new V4JsonPrompt { HighLevelDescription = "x" });
        FluentActions.Invoking(() => Patch(Sample, ideogram))
            .Should().Throw<InvalidOperationException>().WithMessage("*Edit structure*");

        const string other = "{\"1\":{\"class_type\":\"CLIPTextEncode\",\"inputs\":{\"text\":\"{}\"}}}";
        FluentActions.Invoking(() => Patch(other, Layout))
            .Should().Throw<InvalidOperationException>().WithMessage("*Edit structure*");
    }

    [Fact]
    public void UpscalePass_OfAnotherModel_GetsOnlyTheCaption()
    {
        const string upscale = "{\"1\":{\"class_type\":\"CLIPTextEncode\",\"inputs\":{\"text\":\"old\"}}}";
        TextOf(Patch(upscale, Layout, json: false), "1").Should().Be("A poster");
    }
}

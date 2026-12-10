using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;

namespace ImageGenerator.MAUI.Tests.Core.Domain.ComfyUi;

/// <summary>
/// Pins the Ideogram 4.6 sample workflows shipped in comfy-workflows/ (ComfyUI core nodes) to the
/// features each one is meant to switch on: the pickers for text-to-image, the Strength slider for
/// img2img, and the Edit helper (reference images) for the edit and ref-to-image workflows, never
/// for img2img.
/// </summary>
public class Ideogram46SampleWorkflowTests
{
    private static string Sample(string name) => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "TestAssets", name + ".json"));

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 9, 7, 5, 4, TimeSpan.Zero);

    private static ComfyUiRequest Request(string name, string prompt = "p", bool json = false) =>
        new("comfyui/" + name, prompt, json, 123, null, null);

    // Workflows with a LoadImage refuse to patch without an uploaded image.
    private static ComfyUiPatchResult Patch(string name, ComfyUiRequest request) =>
        ComfyUiWorkflowPatcher.Patch(Sample(name), request, FixedNow,
            inputImageNames: name == "Ideogram46-Sample" ? null : ["upload_1.png"]);

    [Theory]
    [InlineData("Ideogram46-Sample", "12")]
    [InlineData("Ideogram46-Edit-Sample", "4")]
    [InlineData("Ideogram46-Edit-Multi-Sample", "4")]
    [InlineData("Ideogram46-Edit-Upscale-Sample", "4")]
    [InlineData("Ideogram46-Img2Img-Sample", "4")]
    [InlineData("Ideogram46-RefToImage-Sample", "4")]
    public void PlainPrompt_GoesIntoThePromptEncode(string name, string promptNode)
    {
        var result = Patch(name, Request(name, "plain prompt"));

        JsonNode.Parse(result.GraphJson)![promptNode]!["inputs"]!["text"]!.GetValue<string>()
            .Should().Be("plain prompt");
        result.SeedNodeIds.Should().NotBeEmpty("every sample has a RandomNoise seed to re-roll");
    }

    [Theory]
    [InlineData("Ideogram46-Sample", "12", """{"high_level_description":"NEW"}""")]
    [InlineData("Ideogram46-Edit-Sample", "4", """{"instruction_caption":{"high_level_instruction":"NEW"}}""")]
    [InlineData("Ideogram46-Img2Img-Sample", "4", """{"high_level_description":"NEW"}""")]
    public void JsonPrompt_GoesIntoTheJsonLiteralEncode(string name, string promptNode, string caption)
    {
        var result = Patch(name, Request(name, caption, json: true));

        JsonNode.Parse(result.GraphJson)![promptNode]!["inputs"]!["text"]!.GetValue<string>()
            .Should().Be(caption);
    }

    [Fact]
    public void TextToImage_OffersAspectRatioAndMegapixelsUpTo16()
    {
        var json = Sample("Ideogram46-Sample");

        ComfyUiWorkflowPatcher.FindResolutionSlot(json).Should().Be(new ComfyUiResolutionSlot(16.0));
        ComfyUiWorkflowPatcher.HasLoadImageNode(json).Should().BeFalse();
        ComfyUiWorkflowPatcher.FindDenoiseSlot(json).Should().BeNull();
    }

    [Fact]
    public void Img2Img_GetsStrengthAndMegapixels_NotTheEditHelper()
    {
        var json = Sample("Ideogram46-Img2Img-Sample");

        ComfyUiWorkflowPatcher.FindDenoiseSlot(json).Should().Be(0.7);
        ComfyUiWorkflowPatcher.FindResolutionSlot(json)
            .Should().Be(new ComfyUiResolutionSlot(4.0, HasAspectRatio: false));
        ComfyUiWorkflowPatcher.TakesReferenceImages(json).Should().BeFalse();
        ComfyUiWorkflowPatcher.CountLoadImageNodes(json).Should().Be(1);
    }

    [Theory]
    [InlineData("Ideogram46-Edit-Sample", 1)]
    [InlineData("Ideogram46-Edit-Multi-Sample", 5)]
    [InlineData("Ideogram46-Edit-Upscale-Sample", 1)]
    [InlineData("Ideogram46-RefToImage-Sample", 5)]
    public void Edits_GetTheEditHelper_NotStrength(string name, int images)
    {
        var json = Sample(name);

        ComfyUiWorkflowPatcher.TakesReferenceImages(json).Should().BeTrue();
        ComfyUiWorkflowPatcher.CountLoadImageNodes(json).Should().Be(images);
        ComfyUiWorkflowPatcher.FindDenoiseSlot(json).Should().BeNull(
            "an edit has no VAE-encoded starting latent to keep");
    }

    [Fact]
    public void Edit_HidesBothResolutionPickers()
    {
        ComfyUiWorkflowPatcher.FindResolutionSlot(Sample("Ideogram46-Edit-Sample")).Should().BeNull(
            "an edit takes the size of image 1");
    }

    [Fact]
    public void EditMulti_WithOneImage_DropsTheUnusedReferenceSlots()
    {
        const string name = "Ideogram46-Edit-Multi-Sample";

        var result = ComfyUiWorkflowPatcher.Patch(
            Sample(name), Request(name), FixedNow, inputImageNames: ["upload_1.png"]);

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        graph["12"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("upload_1.png");
        graph.Select(kv => kv.Key).Should().NotContain(
            ["40", "41", "42", "50", "51", "52", "60", "61", "62", "70", "71", "72"],
            "slots 2-5 go with their scale and VAEEncode nodes");
        graph["22"]!["inputs"]!["latent"]!.AsArray()[0]!.GetValue<string>().Should().Be("21");
        foreach (var id in new[] { "43", "53", "63", "73" })
        {
            graph[id]!["inputs"]!.AsObject().Select(kv => kv.Key).Should().BeEquivalentTo(["conditioning"],
                $"ReferenceLatent {id} passes the conditioning through");
        }
        graph["9"]!["inputs"]!["conditioning"]!.AsArray()[0]!.GetValue<string>().Should().Be("73");
    }

    [Fact]
    public void RefToImage_TakesItsSizeFromThePickers_NotFromImage1()
    {
        const string name = "Ideogram46-RefToImage-Sample";
        var json = Sample(name);
        ComfyUiWorkflowPatcher.FindResolutionSlot(json).Should().Be(new ComfyUiResolutionSlot(4.0));

        var result = ComfyUiWorkflowPatcher.Patch(
            json, new ComfyUiRequest("comfyui/" + name, "p", false, 123, "16:9 (Widescreen)", 2.0),
            FixedNow, inputImageNames: ["upload_1.png", "upload_2.png"]);

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        graph["20"]!["inputs"]!["aspect_ratio"]!.GetValue<string>().Should().Be("16:9 (Widescreen)");
        graph["20"]!["inputs"]!["megapixels"]!.GetValue<double>().Should().Be(2.0);
        foreach (var id in new[] { "5", "6" })
        {
            graph[id]!["inputs"]!["width"]!.AsArray()[0]!.GetValue<string>().Should().Be("20");
        }
        foreach (var id in new[] { "17", "41" })
        {
            graph[id]!["inputs"]!["megapixels"]!.GetValue<double>().Should().Be(1.0,
                "every reference, image 1 included, stays at 1 MP whatever the output size");
        }
        graph["40"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("upload_2.png");
        graph.Select(kv => kv.Key).Should().NotContain(["50", "60", "70"]);
        graph.Select(kv => kv.Value!["class_type"]!.GetValue<string>()).Should().NotContain(
            ["Ideogram46Snapback", "GetImageSize"], "no reference is the image being edited");
        graph["13"]!["inputs"]!["images"]!.AsArray()[0]!.GetValue<string>().Should().Be("11");
    }
}

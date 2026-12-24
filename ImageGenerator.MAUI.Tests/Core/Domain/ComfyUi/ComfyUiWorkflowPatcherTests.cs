using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.ValueObjects.ComfyUi;

namespace ImageGenerator.MAUI.Tests.Core.Domain.ComfyUi;

public class ComfyUiWorkflowPatcherTests
{
    // Shape mirrors the user's "Ideogram workflow_MR" API export: a ResolutionSelector feeding
    // the builder via links, import_json WIRED (link), a RandomNoise seed, a SaveImage — and,
    // crucially, the builder acting as a VIEWER while the REAL prompt is a frozen caption-JSON
    // literal on a flattened-subgraph CLIPTextEncode ("98:24").
    private const string IdeogramTemplate =
        """
        {
          "37":  { "class_type": "ResolutionSelector",
                   "inputs": { "aspect_ratio": "4:3 (Standard)", "megapixels": 1.5 } },
          "165": { "class_type": "RandomNoise",
                   "inputs": { "noise_seed": 1335735769456 } },
          "179": { "class_type": "Ideogram4PromptBuilderKJ",
                   "inputs": { "width": ["37", 0], "height": ["37", 1],
                               "import_json": ["98", 1], "import_mode": "when empty",
                               "background": "old background" } },
          "190": { "class_type": "KSampler",
                   "inputs": { "seed": 42, "steps": 28 } },
          "98:24": { "class_type": "CLIPTextEncode",
                     "inputs": { "text": "{ \"high_level_description\": \"OLD caption\" }",
                                 "clip": ["98:14", 0] } },
          "200": { "class_type": "SaveImage",
                   "inputs": { "images": ["162", 0], "filename_prefix": "Ideogram4" } }
        }
        """;

    // No literal text anywhere — every encoder is link-driven.
    private const string LinkOnlyTemplate =
        """
        {
          "2": { "class_type": "CLIPTextEncode", "inputs": { "text": ["9", 0] } },
          "3": { "class_type": "KSampler", "inputs": { "seed": 7 } }
        }
        """;

    private const string PlainTemplate =
        """
        {
          "3": { "class_type": "KSampler", "inputs": { "seed": 7, "denoise": 1.0 } },
          "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "7": { "class_type": "CLIPTextEncode", "inputs": { "text": "old negative" } }
        }
        """;

    // Two literal loaders (out of id order to pin the lowest-id rule) plus a link-driven one
    // that must never be touched.
    private const string CheckpointTemplate =
        """
        {
          "12": { "class_type": "CheckpointLoaderSimple",
                  "inputs": { "ckpt_name": "refiner.safetensors" } },
          "4":  { "class_type": "CheckpointLoaderSimple",
                  "inputs": { "ckpt_name": "baked.safetensors" } },
          "9":  { "class_type": "CheckpointLoaderSimple",
                  "inputs": { "ckpt_name": ["20", 0] } },
          "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } },
          "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } }
        }
        """;

    private static ComfyUiRequest Request(
        string prompt = "p", bool json = false, long seed = 123,
        string? ar = null, double? mp = null, string? preset = null,
        double? upscaleFactor = null) =>
        new("wf", prompt, json, seed, ar, mp, preset, UpscaleFactor: upscaleFactor);

    [Fact]
    public void JsonMode_PatchesImportJsonAndMode_OverwritingTheWiredLink()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            IdeogramTemplate, Request(prompt: """{"high_level_description":"x"}""", json: true));

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        var builder = graph["179"]!["inputs"]!;
        builder["import_json"]!.GetValue<string>().Should().Be("""{"high_level_description":"x"}""");
        builder["import_mode"]!.GetValue<string>().Should().Be("always");
        result.PromptTargetDescription.Should().Contain("Ideogram4PromptBuilderKJ");
    }

    [Fact]
    public void JsonMode_AlsoReplacesCaptionJsonLiteralTextEncodes()
    {
        // The live-bug shape: the builder is a viewer; the conditioning comes from the frozen
        // caption-JSON literal on the flattened-subgraph CLIPTextEncode. It must be replaced.
        var result = ComfyUiWorkflowPatcher.Patch(
            IdeogramTemplate, Request(prompt: """{"high_level_description":"NEW"}""", json: true));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["98:24"]!["inputs"]!["text"]!.GetValue<string>()
            .Should().Be("""{"high_level_description":"NEW"}""");
        graph["98:24"]!["inputs"]!["clip"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        result.PromptTargetDescription.Should().Contain("1 JSON-literal CLIPTextEncode");
    }

    [Fact]
    public void JsonMode_LeavesPlainTextLiteralEncodesAlone()
    {
        const string withNegative =
            """
            {
              "5":   { "class_type": "Ideogram4PromptBuilderKJ", "inputs": { "import_mode": "when empty" } },
              "7":   { "class_type": "CLIPTextEncode", "inputs": { "text": "blurry, lowres" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(
            withNegative, Request(prompt: """{"a":1}""", json: true));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["7"]!["inputs"]!["text"]!.GetValue<string>().Should().Be("blurry, lowres",
            "non-JSON literals (plain/negative prompts) are not caption sinks");
    }

    [Fact]
    public void JsonMode_LeavesLinkedWidthHeightAndOtherInputsUntouched()
    {
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(json: true));

        var builder = JsonNode.Parse(result.GraphJson)!["179"]!["inputs"]!;
        builder["width"]!.AsArray()[0]!.GetValue<string>().Should().Be("37");
        builder["height"]!.AsArray()[1]!.GetValue<int>().Should().Be(1);
        builder["background"]!.GetValue<string>().Should().Be("old background");
    }

    [Fact]
    public void JsonMode_WithoutBuilderNode_ThrowsWithGuidance()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch(PlainTemplate, Request(json: true));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Ideogram4PromptBuilderKJ*");
    }

    // Minimal upscale/img2img shape: LoadImage feeding a tiled upscaler with its own seed.
    private const string UpscaleTemplate =
        """
        {
          "1": { "class_type": "LoadImage", "inputs": { "image": "input.png" } },
          "3": { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "8": { "class_type": "UltimateSDUpscale", "inputs": { "image": ["1", 0], "seed": 0, "denoise": 0.35 } }
        }
        """;

    [Fact]
    public void HasLoadImageNode_TrueOnlyForLoadImageBearingApiGraphs()
    {
        ComfyUiWorkflowPatcher.HasLoadImageNode(UpscaleTemplate).Should().BeTrue();
        ComfyUiWorkflowPatcher.HasLoadImageNode(PlainTemplate).Should().BeFalse();
        // Probes never throw: UI-format saves and garbage both report false.
        ComfyUiWorkflowPatcher.HasLoadImageNode("""{ "nodes": [ { "type": "LoadImage" } ] }""").Should().BeFalse();
        ComfyUiWorkflowPatcher.HasLoadImageNode("not json").Should().BeFalse();
    }

    // An edit graph with five reference slots, node ids deliberately out of slot order.
    private const string FiveSlotEditTemplate =
        """
        {
          "3":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
          "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
          "13": { "class_type": "LoadImage", "inputs": { "image": "b.png" } },
          "14": { "class_type": "LoadImage", "inputs": { "image": "c.png" } },
          "20": { "class_type": "LoadImage", "inputs": { "image": "d.png" } },
          "21": { "class_type": "LoadImage", "inputs": { "image": "e.png" } },
          "30": { "class_type": "EditConditioning", "inputs": {
                    "conditioning": ["3", 0],
                    "image_1": ["21", 0], "image_2": ["12", 0], "image_3": ["13", 0],
                    "image_4": ["14", 0], "image_5": ["20", 0] } },
          "40": { "class_type": "Snapback", "inputs": { "reference": ["21", 0], "image": ["30", 0] } }
        }
        """;

    [Fact]
    public void CountLoadImageNodes_CountsTheSlots()
    {
        ComfyUiWorkflowPatcher.CountLoadImageNodes(FiveSlotEditTemplate).Should().Be(5);
        ComfyUiWorkflowPatcher.CountLoadImageNodes(UpscaleTemplate).Should().Be(1);
        ComfyUiWorkflowPatcher.CountLoadImageNodes(PlainTemplate).Should().Be(0);
        ComfyUiWorkflowPatcher.CountLoadImageNodes("not json").Should().Be(0);
    }

    [Fact]
    public void InputImages_GoToTheSlotTheirImageInputNames_NotToTheNodeIdOrder()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            FiveSlotEditTemplate, Request(), inputImageNames: ["one.png", "two.png", "three.png", "four.png", "five.png"]);

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        graph["21"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("one.png", "node 21 feeds image_1");
        graph["12"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("two.png");
        graph["13"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("three.png");
        graph["14"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("four.png");
        graph["20"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("five.png");
        result.PromptTargetDescription.Should().Contain("5 image(s) on 5 LoadImage node(s)");
    }

    [Fact]
    public void FewerImagesThanSlots_RemovesTheEmptySlotsAndTheirLinks()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            FiveSlotEditTemplate, Request(), inputImageNames: ["one.png", "two.png"]);

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        graph.Select(p => p.Key).Should().BeEquivalentTo(["3", "12", "21", "30", "40"],
            "slots 3-5 had no image, so their LoadImage nodes are gone");
        var conditioning = graph["30"]!["inputs"]!.AsObject();
        conditioning.Select(p => p.Key).Should().BeEquivalentTo(["conditioning", "image_1", "image_2"]);
        graph["40"]!["inputs"]!["reference"]!.AsArray()[0]!.GetValue<string>().Should().Be("21",
            "image 1 stays wired everywhere it was");
        result.PromptTargetDescription.Should().Contain("3 empty slot(s) removed");
    }

    // The core-node shape: each reference is LoadImage → ImageScaleToTotalPixels → VAEEncode →
    // ReferenceLatent.latent, and the ReferenceLatent nodes chain the conditioning to the guider.
    private const string ChainedFiveSlotEditTemplate =
        """
        {
          "3":  { "class_type": "VAELoader", "inputs": { "vae_name": "flux2-vae.safetensors" } },
          "4":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
          "9":  { "class_type": "BasicGuider", "inputs": { "conditioning": ["73", 0] } },
          "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" },
                  "_meta": { "title": "Image to edit [slot 1]" } },
          "21": { "class_type": "VAEEncode", "inputs": { "pixels": ["12", 0], "vae": ["3", 0] } },
          "22": { "class_type": "ReferenceLatent", "inputs": { "conditioning": ["4", 0], "latent": ["21", 0] } },
          "40": { "class_type": "LoadImage", "inputs": { "image": "b.png" }, "_meta": { "title": "Reference 2 [slot 2]" } },
          "41": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["40", 0], "megapixels": 1.0 },
                  "_meta": { "title": "Reference 2 to 1 MP [slot 2]" } },
          "42": { "class_type": "VAEEncode", "inputs": { "pixels": ["41", 0], "vae": ["3", 0] },
                  "_meta": { "title": "Encode reference 2 [slot 2]" } },
          "43": { "class_type": "ReferenceLatent", "inputs": { "conditioning": ["22", 0], "latent": ["42", 0] } },
          "50": { "class_type": "LoadImage", "inputs": { "image": "c.png" }, "_meta": { "title": "Reference 3 [slot 3]" } },
          "51": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["50", 0], "megapixels": 1.0 },
                  "_meta": { "title": "Reference 3 to 1 MP [slot 3]" } },
          "52": { "class_type": "VAEEncode", "inputs": { "pixels": ["51", 0], "vae": ["3", 0] },
                  "_meta": { "title": "Encode reference 3 [slot 3]" } },
          "53": { "class_type": "ReferenceLatent", "inputs": { "conditioning": ["43", 0], "latent": ["52", 0] } },
          "60": { "class_type": "LoadImage", "inputs": { "image": "d.png" }, "_meta": { "title": "Reference 4 [slot 4]" } },
          "61": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["60", 0], "megapixels": 1.0 },
                  "_meta": { "title": "Reference 4 to 1 MP [slot 4]" } },
          "62": { "class_type": "VAEEncode", "inputs": { "pixels": ["61", 0], "vae": ["3", 0] },
                  "_meta": { "title": "Encode reference 4 [slot 4]" } },
          "63": { "class_type": "ReferenceLatent", "inputs": { "conditioning": ["53", 0], "latent": ["62", 0] } },
          "70": { "class_type": "LoadImage", "inputs": { "image": "e.png" }, "_meta": { "title": "Reference 5 [slot 5]" } },
          "71": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["70", 0], "megapixels": 1.0 },
                  "_meta": { "title": "Reference 5 to 1 MP [slot 5]" } },
          "72": { "class_type": "VAEEncode", "inputs": { "pixels": ["71", 0], "vae": ["3", 0] },
                  "_meta": { "title": "Encode reference 5 [slot 5]" } },
          "73": { "class_type": "ReferenceLatent", "inputs": { "conditioning": ["63", 0], "latent": ["72", 0] } }
        }
        """;

    [Fact]
    public void FewerImagesThanSlots_RemovesTheNodesMarkedWithAnEmptySlot()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            ChainedFiveSlotEditTemplate, Request(), inputImageNames: ["one.png", "two.png"]);

        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();
        graph.Select(p => p.Key).Should().BeEquivalentTo(
            ["3", "4", "9", "12", "21", "22", "40", "41", "42", "43", "53", "63", "73"],
            "slots 3-5 lose their LoadImage, scale and VAEEncode nodes; the ReferenceLatent chain stays");
        graph["40"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("two.png");
        graph["43"]!["inputs"]!["latent"]!.AsArray()[0]!.GetValue<string>().Should().Be("42",
            "slot 2 has an image, so its chain stays whole");
        foreach (var id in new[] { "53", "63", "73" })
        {
            graph[id]!["inputs"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["conditioning"],
                $"ReferenceLatent {id} passes the conditioning through without its latent");
        }
        graph["9"]!["inputs"]!["conditioning"]!.AsArray()[0]!.GetValue<string>().Should().Be("73",
            "the guider stays wired to the end of the chain");
        result.PromptTargetDescription.Should().Contain("3 empty slot(s) removed with 6 [slot k] node(s)");
    }

    [Fact]
    public void WithoutImageInputNames_SlotsFollowTheNodeIds()
    {
        const string template =
            """
            {
              "9": { "class_type": "LoadImage", "inputs": { "image": "x.png" } },
              "4": { "class_type": "LoadImage", "inputs": { "image": "y.png" } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
              "8": { "class_type": "Blend", "inputs": { "a": ["9", 0], "b": ["4", 0] } }
            }
            """;

        var graph = JsonNode.Parse(ComfyUiWorkflowPatcher.Patch(
            template, Request(), inputImageNames: ["first.png", "second.png"]).GraphJson)!;

        graph["4"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("first.png");
        graph["9"]!["inputs"]!["image"]!.GetValue<string>().Should().Be("second.png");
    }

    [Fact]
    public void InputImage_MissingForALoadImageWorkflow_ThrowsWithGuidance()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch(UpscaleTemplate, Request());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Input Image*");
    }

    [Fact]
    public void InputImage_OnAWorkflowWithoutLoadImage_IsIgnored()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            PlainTemplate, Request(), inputImageNames: ["emberforge_abc.png"]);

        result.PromptTargetDescription.Should().NotContain("LoadImage");
    }

    [Fact]
    public void UpscaleFactorSlot_ExactlyOneLiteralUltimateSDUpscale_ReturnsItsBakedValue()
    {
        ComfyUiWorkflowPatcher.FindUpscaleFactorSlot(UpscaleTemplate).Should().BeNull(
            "the minimal template has no literal upscale_by");
        const string withFactor =
            """
            {
              "8": { "class_type": "UltimateSDUpscale", "inputs": { "upscale_by": 2.0, "seed": 0 } }
            }
            """;
        ComfyUiWorkflowPatcher.FindUpscaleFactorSlot(withFactor).Should().Be(2.0);

        const string ambiguous =
            """
            {
              "8": { "class_type": "UltimateSDUpscale", "inputs": { "upscale_by": 2.0 } },
              "9": { "class_type": "UltimateSDUpscale", "inputs": { "upscale_by": 3.0 } }
            }
            """;
        ComfyUiWorkflowPatcher.FindUpscaleFactorSlot(ambiguous).Should().BeNull(
            "two literal nodes make the target ambiguous — same rule as CustomCombo");
        ComfyUiWorkflowPatcher.FindUpscaleFactorSlot(PlainTemplate).Should().BeNull();
        ComfyUiWorkflowPatcher.FindUpscaleFactorSlot("not json").Should().BeNull();
    }

    private const string Img2ImgTemplate =
        """
        {
          "4": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
          "6": { "class_type": "BasicScheduler", "inputs": { "steps": 12, "denoise": 0.5 } },
          "10": { "class_type": "SamplerCustomAdvanced", "inputs": { "sigmas": ["6", 0], "latent_image": ["17", 0] } },
          "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
          "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0] } },
          "17": { "class_type": "VAEEncode", "inputs": { "pixels": ["15", 0] } }
        }
        """;

    [Fact]
    public void ResolutionSlot_WithoutSelector_UsesTheSingleInputImageScaleNode()
    {
        ComfyUiWorkflowPatcher.FindResolutionSlot(Img2ImgTemplateWithScale)
            .Should().Be(new ComfyUiResolutionSlot(4.0, HasAspectRatio: false));

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["11", 0], "megapixels": 4.0 } },
              "11": { "class_type": "VAEDecode", "inputs": {} }
            }
            """).Should().BeNull("a scale node not fed by an input image does not size the job");

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0], "megapixels": 4.0 } },
              "16": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["15", 0], "megapixels": 2.0 } }
            }
            """).Should().BeNull("two scale nodes make the target ambiguous");

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0], "megapixels": 4.0 } },
              "20": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": 1.0 } }
            }
            """).Should().Be(new ComfyUiResolutionSlot(1.0), "a ResolutionSelector takes precedence");
    }

    [Fact]
    public void Megapixels_WithoutSelector_PatchTheInputImageScaleNode()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            Img2ImgTemplateWithScale, Request(ar: "16:9 (Widescreen)", mp: 8.0), inputImageNames: ["up.png"]);

        JsonNode.Parse(result.GraphJson)!["15"]!["inputs"]!["megapixels"]!.GetValue<double>().Should().Be(8.0);
        result.PromptTargetDescription.Should().Contain("megapixels on ImageScaleToTotalPixels node 15");
    }

    private const string Img2ImgTemplateWithScale =
        """
        {
          "4": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
          "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
          "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0], "megapixels": 4.0, "resolution_steps": 16 } },
          "17": { "class_type": "VAEEncode", "inputs": { "pixels": ["15", 0] } }
        }
        """;

    [Fact]
    public void DenoiseSlot_OnlyWhereAnInputImageIsEncodedAndOneLiteralDenoiseExists()
    {
        ComfyUiWorkflowPatcher.FindDenoiseSlot(Img2ImgTemplate).Should().Be(0.5);

        ComfyUiWorkflowPatcher.FindDenoiseSlot(
            """
            {
              "5": { "class_type": "KSampler", "inputs": { "denoise": 1.0, "latent_image": ["6", 0] } },
              "6": { "class_type": "EmptyLatentImage", "inputs": { "width": 1024 } }
            }
            """).Should().BeNull("text-to-image carries denoise 1.0 too, with nothing to keep");

        ComfyUiWorkflowPatcher.FindDenoiseSlot(
            """
            {
              "5": { "class_type": "EditConditioning", "inputs": { "image_1": ["17", 0] } },
              "6": { "class_type": "BasicScheduler", "inputs": { "denoise": 1.0 } },
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "17": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0] } }
            }
            """).Should().BeNull("an edit takes its image as a reference, not as the starting latent");

        ComfyUiWorkflowPatcher.FindDenoiseSlot(
            """
            {
              "6": { "class_type": "BasicScheduler", "inputs": { "denoise": 1.0 } },
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "21": { "class_type": "VAEEncode", "inputs": { "pixels": ["12", 0] } },
              "22": { "class_type": "ReferenceLatent", "inputs": { "latent": ["21", 0] } }
            }
            """).Should().BeNull("a core edit VAE-encodes its image as a reference, not as the starting latent");

        ComfyUiWorkflowPatcher.FindDenoiseSlot(
            """
            {
              "6": { "class_type": "BasicScheduler", "inputs": { "denoise": 0.5 } },
              "7": { "class_type": "KSampler", "inputs": { "denoise": 0.3 } },
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "17": { "class_type": "VAEEncodeForInpaint", "inputs": { "pixels": ["12", 0] } }
            }
            """).Should().BeNull("two literal denoise inputs make the target ambiguous");

        ComfyUiWorkflowPatcher.FindDenoiseSlot("not json").Should().BeNull();
    }

    [Fact]
    public void Denoise_PatchesTheSlotAndNullKeepsTheBakedValue()
    {
        var patched = ComfyUiWorkflowPatcher.Patch(Img2ImgTemplate, Request() with { Denoise = 0.75 },
            inputImageNames: ["up.png"]);
        var node = JsonNode.Parse(patched.GraphJson)!["6"]!["inputs"]!;
        node["denoise"]!.GetValue<double>().Should().Be(0.75);
        patched.PromptTargetDescription.Should().Contain("denoise 0.75 on BasicScheduler node 6");

        var untouched = ComfyUiWorkflowPatcher.Patch(Img2ImgTemplate, Request(), inputImageNames: ["up.png"]);
        JsonNode.Parse(untouched.GraphJson)!["6"]!["inputs"]!["denoise"]!.GetValue<double>().Should().Be(0.5);

        var noSlot = ComfyUiWorkflowPatcher.Patch(PlainTemplate, Request() with { Denoise = 0.75 });
        noSlot.PromptTargetDescription.Should().Contain("workflow keeps its own denoise");
    }

    [Fact]
    public void TakesReferenceImages_TrueWhenAnInputImageReachesAReferenceInput()
    {
        // Edit: the image goes straight into the conditioning's reference input.
        ComfyUiWorkflowPatcher.TakesReferenceImages(
            """
            {
              "5": { "class_type": "EditConditioning", "inputs": { "image_1": ["12", 0] } },
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } }
            }
            """).Should().BeTrue();

        // Edit with an upscaler in front: the path runs through two nodes first.
        ComfyUiWorkflowPatcher.TakesReferenceImages(
            """
            {
              "5": { "class_type": "EditConditioning", "inputs": { "image_1": ["17", 0] } },
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "16": { "class_type": "ImageUpscaleWithModel", "inputs": { "image": ["12", 0] } },
              "17": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["16", 0] } }
            }
            """).Should().BeTrue();

        // Core edit: the encoded image reaches a ReferenceLatent node.
        ComfyUiWorkflowPatcher.TakesReferenceImages(
            """
            {
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "21": { "class_type": "VAEEncode", "inputs": { "pixels": ["12", 0] } },
              "22": { "class_type": "ReferenceLatent", "inputs": { "latent": ["21", 0] } }
            }
            """).Should().BeTrue();

        // Img2img: the image becomes the starting latent; no reference input.
        ComfyUiWorkflowPatcher.TakesReferenceImages(
            """
            {
              "12": { "class_type": "LoadImage", "inputs": { "image": "a.png" } },
              "15": { "class_type": "ImageScaleToTotalPixels", "inputs": { "image": ["12", 0] } },
              "17": { "class_type": "VAEEncode", "inputs": { "pixels": ["15", 0] } },
              "10": { "class_type": "SamplerCustomAdvanced", "inputs": { "latent_image": ["17", 0] } }
            }
            """).Should().BeFalse();

        ComfyUiWorkflowPatcher.TakesReferenceImages(PlainTemplate).Should().BeFalse();
        ComfyUiWorkflowPatcher.TakesReferenceImages("not json").Should().BeFalse();
    }

    [Fact]
    public void ResolutionSlot_PresentOnlyWithAResolutionSelector_WithItsHighestLiteralMegapixels()
    {
        ComfyUiWorkflowPatcher.FindResolutionSlot(PlainTemplate).Should().BeNull(
            "a workflow without a ResolutionSelector sizes itself");
        ComfyUiWorkflowPatcher.FindResolutionSlot("not json").Should().BeNull();
        ComfyUiWorkflowPatcher.FindResolutionSlot("""{ "nodes": [] }""").Should().BeNull();

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": 8.0 } },
              "9": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": 2 } }
            }
            """).Should().Be(new ComfyUiResolutionSlot(8.0));

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "4": { "class_type": "PrimitiveFloat", "inputs": { "value": 6.0 } },
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": ["4", 0], "megapixels": ["4", 0] } }
            }
            """).Should().BeNull("linked inputs are never patched, so neither picker would do anything");
    }

    [Fact]
    public void ResolutionSlot_PartlyLinkedSelector_KeepsThePickerThatWorks()
    {
        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": ["4", 0] } }
            }
            """).Should().Be(new ComfyUiResolutionSlot(null, HasAspectRatio: true));

        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": ["4", 0], "megapixels": 2.0 } }
            }
            """).Should().Be(new ComfyUiResolutionSlot(2.0, HasAspectRatio: false));
    }

    [Fact]
    public void ResolutionSlot_SeveralSelectors_CountALiteralOnAnyOfThem()
    {
        ComfyUiWorkflowPatcher.FindResolutionSlot(
            """
            {
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": ["4", 0], "megapixels": 2.0 } },
              "9": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "1:1 (Square)", "megapixels": ["4", 0] } }
            }
            """).Should().Be(new ComfyUiResolutionSlot(2.0, HasAspectRatio: true));
    }

    [Fact]
    public void UpscaleFactor_PatchesTheLiteralAndNullKeepsTheBakedValue()
    {
        const string template =
            """
            {
              "1": { "class_type": "LoadImage", "inputs": { "image": "input.png" } },
              "3": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } },
              "8": { "class_type": "UltimateSDUpscale", "inputs": { "upscale_by": 2.0, "seed": 0 } }
            }
            """;

        var patched = ComfyUiWorkflowPatcher.Patch(
            template, Request(upscaleFactor: 3.0), inputImageNames: ["x.png"]);
        JsonNode.Parse(patched.GraphJson)!["8"]!["inputs"]!["upscale_by"]!
            .GetValue<double>().Should().Be(3.0);
        patched.PromptTargetDescription.Should().Contain("upscale_by on 1 UltimateSDUpscale");

        var kept = ComfyUiWorkflowPatcher.Patch(template, Request(), inputImageNames: ["x.png"]);
        JsonNode.Parse(kept.GraphJson)!["8"]!["inputs"]!["upscale_by"]!
            .GetValue<double>().Should().Be(2.0);
    }

    [Fact]
    public void UpscaleFactor_OnAWorkflowWithoutTheNode_IsANoOpWithANote()
    {
        var result = ComfyUiWorkflowPatcher.Patch(PlainTemplate, Request(upscaleFactor: 3.0));

        result.PromptTargetDescription.Should().Contain("workflow keeps its own upscale factor");
    }

    [Fact]
    public void PlainMode_PatchesOnlyTheLowestIdLiteralTextEncode()
    {
        var result = ComfyUiWorkflowPatcher.Patch(PlainTemplate, Request(prompt: "new prompt"));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["6"]!["inputs"]!["text"]!.GetValue<string>().Should().Be("new prompt");
        graph["7"]!["inputs"]!["text"]!.GetValue<string>().Should().Be("old negative");
        result.PromptTargetDescription.Should().Contain("node 6");
    }

    [Fact]
    public void PlainMode_OnLinkDrivenWorkflow_ThrowsAndPointsToJsonMode()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch(LinkOnlyTemplate, Request(json: false));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Structured JSON*");
    }

    [Fact]
    public void PlainMode_OnTheIdeogramTemplate_PatchesTheCaptionLiteral()
    {
        // The subgraph encode's literal IS the prompt sink, JSON or not — plain mode hits it.
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(prompt: "plain", json: false));

        JsonNode.Parse(result.GraphJson)!["98:24"]!["inputs"]!["text"]!
            .GetValue<string>().Should().Be("plain");
    }

    [Fact]
    public void PlainMode_NeverPatchesALinkedTextInput()
    {
        const string linked =
            """
            {
              "2": { "class_type": "CLIPTextEncode", "inputs": { "text": ["9", 0] } },
              "5": { "class_type": "CLIPTextEncode", "inputs": { "text": "literal" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(linked, Request(prompt: "new"));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["2"]!["inputs"]!["text"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        graph["5"]!["inputs"]!["text"]!.GetValue<string>().Should().Be("new");
    }

    [Fact]
    public void Seeds_AllLiteralSeedAndNoiseSeedInputsAreRerolled()
    {
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(json: true, seed: 999));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["165"]!["inputs"]!["noise_seed"]!.GetValue<long>().Should().Be(999);
        graph["190"]!["inputs"]!["seed"]!.GetValue<long>().Should().Be(999);
        result.SeedNodeIds.Should().BeEquivalentTo(["165", "190"]);
    }

    [Fact]
    public void Seeds_LinkedOrStringSeedInputsStayUntouched()
    {
        const string template =
            """
            {
              "1": { "class_type": "KSampler", "inputs": { "seed": ["8", 0] } },
              "2": { "class_type": "Whatever", "inputs": { "seed": "not-a-number" } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(seed: 999));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["1"]!["inputs"]!["seed"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        graph["2"]!["inputs"]!["seed"]!.GetValue<string>().Should().Be("not-a-number");
        result.SeedNodeIds.Should().BeEmpty();
    }

    [Fact]
    public void Resolution_PatchesAspectRatioAndMegapixelsOnSelectorNodes()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            IdeogramTemplate, Request(json: true, ar: "9:16 (Portrait Widescreen)", mp: 2.0));

        var selector = JsonNode.Parse(result.GraphJson)!["37"]!["inputs"]!;
        selector["aspect_ratio"]!.GetValue<string>().Should().Be("9:16 (Portrait Widescreen)");
        selector["megapixels"]!.GetValue<double>().Should().Be(2.0);
        result.PromptTargetDescription.Should().Contain("ResolutionSelector");
    }

    [Fact]
    public void Resolution_NullValuesLeaveTheSelectorUntouched()
    {
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(json: true));

        var selector = JsonNode.Parse(result.GraphJson)!["37"]!["inputs"]!;
        selector["aspect_ratio"]!.GetValue<string>().Should().Be("4:3 (Standard)");
        selector["megapixels"]!.GetValue<double>().Should().Be(1.5);
    }

    [Fact]
    public void Resolution_LinkedInputsAreKept_AndTheNoteSaysSo()
    {
        const string template =
            """
            {
              "4": { "class_type": "PrimitiveFloat", "inputs": { "value": 6.0 } },
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": ["4", 0], "megapixels": ["4", 0] } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(ar: "1:1 (Square)", mp: 2.0));

        var selector = JsonNode.Parse(result.GraphJson)!["5"]!["inputs"]!;
        selector["aspect_ratio"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        selector["megapixels"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        result.PromptTargetDescription.Should().Contain("workflow keeps its own resolution")
            .And.NotContain("resolution on");
    }

    [Fact]
    public void Resolution_MixedSelector_PatchesOnlyTheLiteral()
    {
        const string template =
            """
            {
              "4": { "class_type": "PrimitiveFloat", "inputs": { "value": 6.0 } },
              "5": { "class_type": "ResolutionSelector", "inputs": { "aspect_ratio": "3:2 (Photo)", "megapixels": ["4", 0] } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(ar: "1:1 (Square)", mp: 2.0));

        var selector = JsonNode.Parse(result.GraphJson)!["5"]!["inputs"]!;
        selector["aspect_ratio"]!.GetValue<string>().Should().Be("1:1 (Square)");
        selector["megapixels"]!.GetValueKind().Should().Be(JsonValueKind.Array);
        result.PromptTargetDescription.Should().Contain("resolution on 1 ResolutionSelector node(s) (1 linked input(s) kept)");
    }

    [Fact]
    public void Resolution_WithoutSelectorNode_SkipsSilentlyAndNotesIt()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            PlainTemplate, Request(ar: "1:1 (Square)", mp: 1.0));

        result.PromptTargetDescription.Should().Contain("no ResolutionSelector");
    }

    [Fact]
    public void UiFormatSave_ThrowsWithExportApiGuidance()
    {
        const string uiFormat = """{ "nodes": [ { "id": 1 } ], "links": [] }""";

        var act = () => ComfyUiWorkflowPatcher.Patch(uiFormat, Request());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Export (API)*");
    }

    [Fact]
    public void MalformedJson_ThrowsJsonException()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch("{ not json", Request());

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void EmptyGraph_Throws()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch("""{ "extra": 1 }""", Request());

        act.Should().Throw<InvalidOperationException>().WithMessage("*no nodes*");
    }

    [Fact]
    public void Output_IsValidJsonAndPreservesUnrelatedNodes()
    {
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(json: true));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["200"]!["inputs"]!["filename_prefix"]!.GetValue<string>().Should().Be("Ideogram4");
        graph["200"]!["inputs"]!["images"]!.GetValueKind().Should().Be(JsonValueKind.Array);
    }

    // ---- baked-model slot probe (read-only display) ---------------------------------------

    [Fact]
    public void Patch_NeverTouchesLoaderNames()
    {
        var result = ComfyUiWorkflowPatcher.Patch(CheckpointTemplate, Request());

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["4"]!["inputs"]!["ckpt_name"]!.GetValue<string>().Should().Be("baked.safetensors");
        graph["12"]!["inputs"]!["ckpt_name"]!.GetValue<string>().Should().Be("refiner.safetensors");
        result.PromptTargetDescription.Should().NotContain("ckpt_name").And.NotContain("checkpoint");
    }

    [Fact]
    public void FindBakedModelSlot_CheckpointTemplate_ReturnsLowestIdLiteralAsCheckpointKind()
    {
        ComfyUiWorkflowPatcher.FindBakedModelSlot(CheckpointTemplate)
            .Should().Be(new ComfyUiModelSlot(ComfyUiLoaderKind.Checkpoint, "baked.safetensors"));
    }

    [Fact]
    public void FindBakedModelSlot_LinkOnlyOrAbsentLoader_ReturnsNull()
    {
        const string linkOnlyLoader =
            """
            {
              "4": { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": ["20", 0] } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } }
            }
            """;

        ComfyUiWorkflowPatcher.FindBakedModelSlot(linkOnlyLoader).Should().BeNull();
        ComfyUiWorkflowPatcher.FindBakedModelSlot(PlainTemplate).Should().BeNull();
    }

    [Fact]
    public void FindBakedModelSlot_InvalidJsonOrUiFormat_ReturnsNullWithoutThrowing()
    {
        ComfyUiWorkflowPatcher.FindBakedModelSlot("{ not json").Should().BeNull();
        ComfyUiWorkflowPatcher.FindBakedModelSlot("""{ "nodes": [ { "id": 1 } ] }""").Should().BeNull();
    }

    // ---- UNETLoader (split-loader workflows) ----------------------------------------------
    // Mirrors the user's real Ideogram graph: when TWO UNETLoaders hold DIFFERENT models
    // (conditional + unconditional feeding a DualModelGuider), there is no single model to
    // name — no slot. Only an exactly-one literal UNETLoader qualifies as the workflow's
    // baked model for the read-only display.

    // One literal UNETLoader; the link-driven second one must not count toward the
    // exactly-one rule.
    private const string SingleUnetTemplate =
        """
        {
          "10": { "class_type": "UNETLoader",
                  "inputs": { "unet_name": "flux-dev.safetensors", "weight_dtype": "default" } },
          "11": { "class_type": "UNETLoader",
                  "inputs": { "unet_name": ["20", 0], "weight_dtype": "default" } },
          "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
        }
        """;

    private const string DualUnetTemplate =
        """
        {
          "10": { "class_type": "UNETLoader",
                  "inputs": { "unet_name": "ideogram4_fp8_scaled.safetensors", "weight_dtype": "default" } },
          "12": { "class_type": "UNETLoader",
                  "inputs": { "unet_name": "ideogram4_unconditional_fp8_scaled.safetensors", "weight_dtype": "default" } },
          "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
        }
        """;

    [Fact]
    public void FindBakedModelSlot_SingleLiteralUnet_ReturnsUnetKind()
    {
        ComfyUiWorkflowPatcher.FindBakedModelSlot(SingleUnetTemplate)
            .Should().Be(new ComfyUiModelSlot(ComfyUiLoaderKind.Unet, "flux-dev.safetensors"));
    }

    [Fact]
    public void FindBakedModelSlot_TwoLiteralUnets_ReturnsNull()
    {
        ComfyUiWorkflowPatcher.FindBakedModelSlot(DualUnetTemplate).Should().BeNull();
    }

    [Fact]
    public void FindBakedModelSlot_CheckpointWinsOverUnet()
    {
        const string bothKinds =
            """
            {
              "4":  { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": "baked.safetensors" } },
              "10": { "class_type": "UNETLoader", "inputs": { "unet_name": "flux-dev.safetensors" } },
              "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } }
            }
            """;

        ComfyUiWorkflowPatcher.FindBakedModelSlot(bothKinds)
            .Should().Be(new ComfyUiModelSlot(ComfyUiLoaderKind.Checkpoint, "baked.safetensors"));
    }

    // ---- SageAttention runtime injection ------------------------------------------------

    private const string DualSageTemplate =
        """
        {
          "emberforge:sage:1": { "class_type": "Note", "inputs": {} },
          "98:23":  { "class_type": "UNETLoader", "inputs": { "unet_name": "base.safetensors" } },
          "98:154": { "class_type": "UNETLoader", "inputs": { "unet_name": "negative.safetensors" } },
          "98:157": { "class_type": "LoraLoaderModelOnly", "inputs": { "model": ["98:23", 0] } },
          "98:300": { "class_type": "Epsilon Scaling", "inputs": { "model": ["98:23", 0] } },
          "98:155": { "class_type": "DualModelGuider",
                      "inputs": { "model": ["98:157", 0], "model_negative": ["98:154", 0] } },
          "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } }
        }
        """;

    [Fact]
    public void SageAttention_Disabled_LeavesModelEdgesAndResultMetadataUntouched()
    {
        var result = ComfyUiWorkflowPatcher.Patch(DualSageTemplate, Request());
        var graph = JsonNode.Parse(result.GraphJson)!;

        graph["98:157"]!["inputs"]!["model"]![0]!.GetValue<string>().Should().Be("98:23");
        graph.AsObject().Any(node =>
            node.Value?["class_type"]?.GetValue<string>() == "PathchSageAttentionKJ")
            .Should().BeFalse();
        result.SageAttentionNodeIds.Should().BeEmpty();
        result.SageAttentionLoaderIds.Should().BeEmpty();
    }

    [Fact]
    public void SageAttention_DualUnet_NonnumericIds_PatchesEveryConsumerBeforeLoraAndGuider()
    {
        var result = ComfyUiWorkflowPatcher.Patch(
            DualSageTemplate, Request(), useSageAttention: true);
        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();

        result.SageAttentionLoaderIds.Should().BeEquivalentTo(["98:23", "98:154"]);
        result.SageAttentionNodeIds.Should().Equal(
            ["emberforge:sage:2", "emberforge:sage:3"],
            "the existing emberforge:sage:1 key forces deterministic collision avoidance");

        var baseSageEntry = graph.Single(node =>
            node.Value?["class_type"]?.GetValue<string>() == "PathchSageAttentionKJ"
            && node.Value["inputs"]!["model"]![0]!.GetValue<string>() == "98:23");
        var baseSage = baseSageEntry.Value!;
        baseSage["class_type"]!.GetValue<string>().Should().Be("PathchSageAttentionKJ");
        baseSage["inputs"]!["model"]![0]!.GetValue<string>().Should().Be("98:23");
        baseSage["inputs"]!["sage_attention"]!.GetValue<string>().Should().Be("auto");
        graph["98:157"]!["inputs"]!["model"]![0]!.GetValue<string>()
            .Should().Be(baseSageEntry.Key, "Sage must sit before the LoRA loader");
        graph["98:300"]!["inputs"]!["model"]![0]!.GetValue<string>()
            .Should().Be(baseSageEntry.Key, "all consumers share one patch per loader");

        var negativeSageId = graph.Single(node =>
            node.Value?["class_type"]?.GetValue<string>() == "PathchSageAttentionKJ"
            && node.Value["inputs"]!["model"]![0]!.GetValue<string>() == "98:154").Key;
        graph["98:155"]!["inputs"]!["model_negative"]![0]!.GetValue<string>()
            .Should().Be(negativeSageId);
        result.PromptTargetDescription.Should().Contain("SageAttention on 2 model loader(s)");
    }

    [Theory]
    [InlineData("CheckpointLoaderSimple")]
    [InlineData("UNETLoader")]
    [InlineData("UnetLoaderGGUF")]
    public void SageAttention_RecognizesEverySupportedLoaderClass(string loaderClass)
    {
        var template =
            $$"""
            {
              "loader": { "class_type": "{{loaderClass}}", "inputs": {} },
              "consumer": { "class_type": "ModelConsumer", "inputs": { "model": ["loader", 0] } },
              "text": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), useSageAttention: true);

        result.SageAttentionLoaderIds.Should().Equal("loader");
        result.SageAttentionNodeIds.Should().ContainSingle();
    }

    [Fact]
    public void SageAttention_Checkpoint_RewiresOnlyModelSlot_LeavingClipAndVaeLinksUntouched()
    {
        const string template =
            """
            {
              "4": { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": "model.safetensors" } },
              "5": { "class_type": "ModelConsumer", "inputs": { "model": ["4", 0] } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "clip": ["4", 1], "text": "old" } },
              "7": { "class_type": "VAEConsumer", "inputs": { "vae": ["4", 2] } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), useSageAttention: true);
        var graph = JsonNode.Parse(result.GraphJson)!;
        var sageId = result.SageAttentionNodeIds.Single();

        graph["5"]!["inputs"]!["model"]![0]!.GetValue<string>().Should().Be(sageId);
        graph["6"]!["inputs"]!["clip"]![0]!.GetValue<string>().Should().Be("4");
        graph["6"]!["inputs"]!["clip"]![1]!.GetValue<int>().Should().Be(1);
        graph["7"]!["inputs"]!["vae"]![0]!.GetValue<string>().Should().Be("4");
        graph["7"]!["inputs"]!["vae"]![1]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void SageAttention_ExistingPatch_IsCoveredWithoutDoubleWrappingAndKeepsItsMode()
    {
        const string template =
            """
            {
              "4": { "class_type": "UNETLoader", "inputs": { "unet_name": "model.safetensors" } },
              "5": { "class_type": "PathchSageAttentionKJ",
                     "inputs": { "model": ["4", 0], "sage_attention": "sageattn3" } },
              "6": { "class_type": "ModelConsumer", "inputs": { "model": ["5", 0] } },
              "7": { "class_type": "CLIPTextEncode", "inputs": { "text": "old" } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), useSageAttention: true);
        var graph = JsonNode.Parse(result.GraphJson)!.AsObject();

        result.SageAttentionNodeIds.Should().Equal("5");
        result.SageAttentionLoaderIds.Should().Equal("4");
        graph.Count(node => node.Value?["class_type"]?.GetValue<string>() == "PathchSageAttentionKJ")
            .Should().Be(1);
        graph["5"]!["inputs"]!["sage_attention"]!.GetValue<string>().Should().Be("sageattn3");
    }

    [Fact]
    public void SageAttention_EnabledWithoutSupportedModelEdge_FailsClearly()
    {
        var act = () => ComfyUiWorkflowPatcher.Patch(
            PlainTemplate, Request(), useSageAttention: true);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*no supported MODEL edge*turn off*Use SageAttention*");
    }

    // ---- CustomCombo quality preset --------------------------------------------------------
    // Mirrors the Ideogram4 sample's node 98:156: choice + 0-based index over option1..option4
    // (empty = unused slot). The class is generic, so only an EXACTLY-ONE CustomCombo graph
    // exposes a slot; probe and patch share the targeting so offer and patch always agree.

    private const string ComboTemplate =
        """
        {
          "98:156": { "class_type": "CustomCombo",
                      "inputs": { "choice": "Default", "index": 1,
                                  "option1": "Quality", "option2": "Default",
                                  "option3": "Turbo", "option4": "" } },
          "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
        }
        """;

    private const string DualComboTemplate =
        """
        {
          "20": { "class_type": "CustomCombo",
                  "inputs": { "choice": "Default", "index": 1,
                              "option1": "Quality", "option2": "Default", "option3": "", "option4": "" } },
          "21": { "class_type": "CustomCombo",
                  "inputs": { "choice": "euler", "index": 0,
                              "option1": "euler", "option2": "dpmpp_2m", "option3": "", "option4": "" } },
          "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
          "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
        }
        """;

    [Fact]
    public void FindQualityPresetSlot_SingleCombo_ReturnsBakedChoiceAndNonEmptyOptions()
    {
        var slot = ComfyUiWorkflowPatcher.FindQualityPresetSlot(ComboTemplate);

        slot.Should().NotBeNull();
        slot.BakedChoice.Should().Be("Default");
        slot.Options.Should().Equal("Quality", "Default", "Turbo");
    }

    [Fact]
    public void FindQualityPresetSlot_NoCombo_ReturnsNull()
    {
        ComfyUiWorkflowPatcher.FindQualityPresetSlot(PlainTemplate).Should().BeNull();
    }

    [Fact]
    public void FindQualityPresetSlot_TwoCombos_ReturnsNull()
    {
        // The class is generic (the second combo here picks a sampler) — with two of them the
        // quality target is ambiguous, so neither is offered.
        ComfyUiWorkflowPatcher.FindQualityPresetSlot(DualComboTemplate).Should().BeNull();
    }

    [Fact]
    public void FindQualityPresetSlot_LinkDrivenChoice_ReturnsNull()
    {
        const string linkDriven =
            """
            {
              "20": { "class_type": "CustomCombo",
                      "inputs": { "choice": ["9", 0], "index": 1,
                                  "option1": "Quality", "option2": "Default", "option3": "", "option4": "" } },
              "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
            }
            """;

        ComfyUiWorkflowPatcher.FindQualityPresetSlot(linkDriven).Should().BeNull();
    }

    [Fact]
    public void FindQualityPresetSlot_AllOptionsEmpty_ReturnsNull()
    {
        const string optionless =
            """
            {
              "20": { "class_type": "CustomCombo",
                      "inputs": { "choice": "x", "index": 0,
                                  "option1": "", "option2": "", "option3": "", "option4": "" } },
              "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
            }
            """;

        ComfyUiWorkflowPatcher.FindQualityPresetSlot(optionless).Should().BeNull();
    }

    [Fact]
    public void FindQualityPresetSlot_InvalidJsonOrUiFormat_ReturnsNullWithoutThrowing()
    {
        ComfyUiWorkflowPatcher.FindQualityPresetSlot("not json at all").Should().BeNull();
        ComfyUiWorkflowPatcher.FindQualityPresetSlot("""{ "nodes": [ { "id": 1 } ] }""").Should().BeNull();
    }

    [Fact]
    public void Preset_PatchesChoiceAndMatchingZeroBasedIndex()
    {
        var result = ComfyUiWorkflowPatcher.Patch(ComboTemplate, Request(preset: "Turbo"));

        var inputs = JsonNode.Parse(result.GraphJson)!["98:156"]!["inputs"]!;
        inputs["choice"]!.GetValue<string>().Should().Be("Turbo");
        inputs["index"]!.GetValue<int>().Should().Be(2, "Turbo is option3 = slot position 2 (0-based)");
        result.PromptTargetDescription.Should().Contain("choice+index on CustomCombo node 98:156");
    }

    [Fact]
    public void Preset_Null_LeavesComboUntouched()
    {
        var result = ComfyUiWorkflowPatcher.Patch(ComboTemplate, Request());

        var inputs = JsonNode.Parse(result.GraphJson)!["98:156"]!["inputs"]!;
        inputs["choice"]!.GetValue<string>().Should().Be("Default");
        inputs["index"]!.GetValue<int>().Should().Be(1);
        result.PromptTargetDescription.Should().NotContain("CustomCombo");
    }

    [Fact]
    public void Preset_NotAmongOptions_LeavesComboUntouchedAndNotesIt()
    {
        var result = ComfyUiWorkflowPatcher.Patch(ComboTemplate, Request(preset: "Ludicrous"));

        var inputs = JsonNode.Parse(result.GraphJson)!["98:156"]!["inputs"]!;
        inputs["choice"]!.GetValue<string>().Should().Be("Default");
        result.PromptTargetDescription.Should().Contain("preset not among the CustomCombo options");
    }

    [Fact]
    public void Preset_TwoCombos_LeavesBothUntouchedAndNotesIt()
    {
        // Belt-and-braces for a template edited after selection — same invariant as the
        // multi-UNET no-op.
        var result = ComfyUiWorkflowPatcher.Patch(DualComboTemplate, Request(preset: "Quality"));

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["20"]!["inputs"]!["choice"]!.GetValue<string>().Should().Be("Default");
        graph["21"]!["inputs"]!["choice"]!.GetValue<string>().Should().Be("euler");
        result.PromptTargetDescription.Should().Contain("no unambiguous CustomCombo");
    }

    [Fact]
    public void Preset_LinkDrivenIndex_PatchesChoiceButPreservesTheLink()
    {
        const string linkIndex =
            """
            {
              "20": { "class_type": "CustomCombo",
                      "inputs": { "choice": "Default", "index": ["9", 0],
                                  "option1": "Quality", "option2": "Default", "option3": "Turbo", "option4": "" } },
              "6":  { "class_type": "CLIPTextEncode", "inputs": { "text": "old positive" } },
              "3":  { "class_type": "KSampler", "inputs": { "seed": 7 } }
            }
            """;

        var result = ComfyUiWorkflowPatcher.Patch(linkIndex, Request(preset: "Turbo"));

        var inputs = JsonNode.Parse(result.GraphJson)!["20"]!["inputs"]!;
        inputs["choice"]!.GetValue<string>().Should().Be("Turbo");
        inputs["index"]!.GetValueKind().Should().Be(JsonValueKind.Array, "link-driven inputs are never touched");
    }

    // ---- %date% expansion in filename_prefix --------------------------------------------
    // The browser frontend expands %date:FORMAT% at queue time; the SERVER takes the prefix
    // literally and the ':' inside an unexpanded token is path-invalid on Windows (the live
    // WinError 267 failure). Fixed timestamp exercises zero-padding on M/d/h/m/s.

    private static readonly DateTimeOffset FixedNow =
        new(2026, 6, 9, 7, 5, 4, TimeSpan.Zero);

    private static string PatchPrefix(string prefix)
    {
        var template =
            $$"""
            {
              "6":   { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } },
              "200": { "class_type": "SaveImage",
                       "inputs": { "images": ["162", 0], "filename_prefix": {{JsonSerializer.Serialize(prefix)}} } }
            }
            """;
        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), FixedNow);
        return JsonNode.Parse(result.GraphJson)!["200"]!["inputs"]!["filename_prefix"]!.GetValue<string>();
    }

    [Fact]
    public void FilenamePrefix_DateToken_ExpandsWithInjectedTimestamp()
    {
        // The user's real workflow_MR prefix shape.
        PatchPrefix("%date:yyyy-MM%/Ideogram4_%date:hhmmss%")
            .Should().Be("2026-06/Ideogram4_070504");
    }

    [Fact]
    public void FilenamePrefix_DateToken_AllFormatChars_PadCorrectly()
    {
        PatchPrefix("%date:yyyy yy MM M dd d hh h mm m ss s%")
            .Should().Be("2026 26 06 6 09 9 07 7 05 5 04 4");
    }

    [Fact]
    public void FilenamePrefix_DateToken_HhIsTwentyFourHourPadded()
    {
        var evening = new DateTimeOffset(2026, 6, 10, 21, 14, 49, TimeSpan.Zero);
        var template =
            """
            {
              "6":   { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } },
              "200": { "class_type": "SaveImage",
                       "inputs": { "filename_prefix": "Ideogram4_%date:hhmmss%" } }
            }
            """;
        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), evening);

        // Matches the frozen "Ideogram4_211449" stamp observed in the live export.
        JsonNode.Parse(result.GraphJson)!["200"]!["inputs"]!["filename_prefix"]!
            .GetValue<string>().Should().Be("Ideogram4_211449");
    }

    [Fact]
    public void FilenamePrefix_BareDateToken_UsesDefaultFormat()
    {
        PatchPrefix("img_%date%").Should().Be("img_20260609070504");
    }

    [Fact]
    public void FilenamePrefix_MultipleTokens_AllExpanded()
    {
        PatchPrefix("%date:yyyy%/%date:MM%/%date:dd%").Should().Be("2026/06/09");
    }

    [Fact]
    public void FilenamePrefix_UnknownSpecChars_PassThroughVerbatim()
    {
        PatchPrefix("%date:yyyy_MM~dd%").Should().Be("2026_06~09");
    }

    [Fact]
    public void FilenamePrefix_UnterminatedToken_IsLeftVerbatim()
    {
        PatchPrefix("img_%date:yyyy").Should().Be("img_%date:yyyy");
    }

    [Fact]
    public void FilenamePrefix_ExpandedResult_ContainsNoPercentOrColon()
    {
        // The WinError 267 guard: nothing path-invalid may survive expansion.
        var expanded = PatchPrefix("%date:yyyy-MM%/Ideogram4_%date:hhmmss%");
        expanded.Should().NotContain("%").And.NotContain(":");
    }

    [Fact]
    public void FilenamePrefix_LinkValue_IsLeftUntouched()
    {
        const string template =
            """
            {
              "6":   { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } },
              "200": { "class_type": "SaveImage", "inputs": { "filename_prefix": ["9", 0] } }
            }
            """;
        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), FixedNow);

        JsonNode.Parse(result.GraphJson)!["200"]!["inputs"]!["filename_prefix"]!
            .GetValueKind().Should().Be(JsonValueKind.Array);
        result.PromptTargetDescription.Should().NotContain("%date%");
    }

    [Fact]
    public void FilenamePrefix_WithoutToken_IsUnchangedAndNoNoteEmitted()
    {
        var result = ComfyUiWorkflowPatcher.Patch(IdeogramTemplate, Request(json: true), FixedNow);

        JsonNode.Parse(result.GraphJson)!["200"]!["inputs"]!["filename_prefix"]!
            .GetValue<string>().Should().Be("Ideogram4");
        result.PromptTargetDescription.Should().NotContain("%date%");
    }

    [Fact]
    public void DateExpansion_AppliesToEveryNodeWithFilenamePrefix_AndNotesTheCount()
    {
        const string template =
            """
            {
              "6":   { "class_type": "CLIPTextEncode", "inputs": { "text": "x" } },
              "200": { "class_type": "SaveImage", "inputs": { "filename_prefix": "%date:yyyy%/a" } },
              "201": { "class_type": "SaveImage", "inputs": { "filename_prefix": "%date:yyyy%/b" } }
            }
            """;
        var result = ComfyUiWorkflowPatcher.Patch(template, Request(), FixedNow);

        var graph = JsonNode.Parse(result.GraphJson)!;
        graph["200"]!["inputs"]!["filename_prefix"]!.GetValue<string>().Should().Be("2026/a");
        graph["201"]!["inputs"]!["filename_prefix"]!.GetValue<string>().Should().Be("2026/b");
        result.PromptTargetDescription.Should().Contain("%date% expanded on 2 filename_prefix input(s)");
    }
}

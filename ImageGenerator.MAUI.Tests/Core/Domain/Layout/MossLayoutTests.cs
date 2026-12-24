using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Core.Domain.Layout;
using Element = ImageGenerator.MAUI.Core.Domain.Ideogram.Element;

namespace ImageGenerator.MAUI.Tests.Core.Domain.Layout;

/// <summary>The expected sizes and pixel boxes come from ComfyUI's own Python formulas.</summary>
public class MossLayoutTests
{
    // The example of MOSS-Image's README, for a 1024x1024 image.
    private const string Native =
        "{\"summary\":{\"meta\":[\"poster\"],\"canvas\":\"single\",\"caption\":\"A travel poster.\"},\"items\":[" +
        "{\"label\":\"text\",\"caption\":\"Title.\",\"text\":\"EXPLORE\",\"bbox\":[-416,-384,-288,384]}," +
        "{\"label\":\"object\",\"caption\":\"A mountain.\",\"bbox\":[-192,-288,384,288]}]," +
        "\"bbox_coord_space\":\"abs_centralized\",\"bbox_format\":\"yxyx\"}";

    [Theory]
    [InlineData("1:1 (Square)", 0.5, 16, 720, 720)]
    [InlineData("1:1 (Square)", 1.0, 8, 1024, 1024)]
    [InlineData("1:1 (Square)", 1.5, 16, 1248, 1248)]
    [InlineData("1:1 (Square)", 2.0, 16, 1456, 1456)]
    [InlineData("1:1 (Square)", 4.0, 16, 2048, 2048)]
    [InlineData("2:3 (Portrait Photo)", 0.5, 16, 592, 880)]
    [InlineData("2:3 (Portrait Photo)", 1.0, 8, 840, 1256)]
    [InlineData("2:3 (Portrait Photo)", 1.5, 16, 1024, 1536)]
    [InlineData("2:3 (Portrait Photo)", 2.0, 16, 1184, 1776)]
    [InlineData("2:3 (Portrait Photo)", 4.0, 16, 1680, 2512)]
    [InlineData("3:2 (Photo)", 0.5, 16, 880, 592)]
    [InlineData("3:2 (Photo)", 1.0, 8, 1256, 840)]
    [InlineData("3:2 (Photo)", 1.5, 16, 1536, 1024)]
    [InlineData("3:2 (Photo)", 2.0, 16, 1776, 1184)]
    [InlineData("3:2 (Photo)", 4.0, 16, 2512, 1680)]
    [InlineData("3:4 (Portrait Standard)", 0.5, 16, 624, 832)]
    [InlineData("3:4 (Portrait Standard)", 1.0, 8, 888, 1184)]
    [InlineData("3:4 (Portrait Standard)", 1.5, 16, 1088, 1456)]
    [InlineData("3:4 (Portrait Standard)", 2.0, 16, 1248, 1680)]
    [InlineData("3:4 (Portrait Standard)", 4.0, 16, 1776, 2368)]
    [InlineData("4:3 (Standard)", 0.5, 16, 832, 624)]
    [InlineData("4:3 (Standard)", 1.0, 8, 1184, 888)]
    [InlineData("4:3 (Standard)", 1.5, 16, 1456, 1088)]
    [InlineData("4:3 (Standard)", 2.0, 16, 1680, 1248)]
    [InlineData("4:3 (Standard)", 4.0, 16, 2368, 1776)]
    [InlineData("9:16 (Portrait Widescreen)", 0.5, 16, 544, 960)]
    [InlineData("9:16 (Portrait Widescreen)", 1.0, 8, 768, 1368)]
    [InlineData("9:16 (Portrait Widescreen)", 1.5, 16, 944, 1680)]
    [InlineData("9:16 (Portrait Widescreen)", 2.0, 16, 1088, 1936)]
    [InlineData("9:16 (Portrait Widescreen)", 4.0, 16, 1536, 2736)]
    [InlineData("16:9 (Widescreen)", 0.5, 16, 960, 544)]
    [InlineData("16:9 (Widescreen)", 1.0, 8, 1368, 768)]
    [InlineData("16:9 (Widescreen)", 1.5, 16, 1680, 944)]
    [InlineData("16:9 (Widescreen)", 2.0, 16, 1936, 1088)]
    [InlineData("16:9 (Widescreen)", 4.0, 16, 2736, 1536)]
    [InlineData("21:9 (Ultrawide)", 0.5, 16, 1104, 480)]
    [InlineData("21:9 (Ultrawide)", 1.0, 8, 1568, 672)]
    [InlineData("21:9 (Ultrawide)", 1.5, 16, 1920, 816)]
    [InlineData("21:9 (Ultrawide)", 2.0, 16, 2208, 944)]
    [InlineData("21:9 (Ultrawide)", 4.0, 16, 3136, 1344)]
    public void OutputSize_MatchesResolutionSelector(string ratio, double megapixels, int multiple, int width, int height) =>
        ComfyUiOutputSize.Select(ratio, megapixels, multiple).Should().Be((width, height));

    [Fact]
    public void OutputSize_PicksReplaceTheWorkflowsOwn_ButNotAFixedSize()
    {
        var selector = new ComfyUiOutputSize(null, null, "3:4 (Portrait Standard)", 1.5, 16);
        selector.Resolve(null, null).Should().Be((1088, 1456));
        selector.Resolve("1:1 (Square)", 1).Should().Be((1024, 1024));
        selector.Resolve("nonsense", 1).Should().BeNull();
        new ComfyUiOutputSize(1000, 600).Resolve(null, null).Should().Be((992, 592), "a latent cell is 16 pixels");
        new ComfyUiOutputSize(640, 480).Resolve("1:1 (Square)", 4).Should().Be((640, 480));
    }

    [Theory]
    [InlineData(1024, 1024, "0,0,1000,1000", "-512,-512,512,512")]
    [InlineData(1024, 1024, "100,200,300,400", "-410,-308,-204,-102")]
    [InlineData(1024, 1024, "333,1,667,999", "-172,-511,172,511")]
    [InlineData(1024, 1024, "125,250,500,750", "-384,-256,0,256")]
    [InlineData(1088, 1456, "0,0,1000,1000", "-728,-544,728,544")]
    [InlineData(1088, 1456, "100,200,300,400", "-583,-327,-291,-108")]
    [InlineData(1088, 1456, "333,1,667,999", "-244,-543,244,543")]
    [InlineData(1088, 1456, "125,250,500,750", "-546,-272,0,272")]
    [InlineData(1888, 800, "0,0,1000,1000", "-400,-944,400,944")]
    [InlineData(1888, 800, "100,200,300,400", "-320,-567,-160,-188")]
    [InlineData(1888, 800, "333,1,667,999", "-134,-943,134,943")]
    [InlineData(1888, 800, "125,250,500,750", "-300,-472,0,472")]
    public void ToPixels_MatchesComfyUisLayoutNode(int width, int height, string grid, string pixels)
    {
        var layout = new MossLayout
        {
            Caption = "c",
            Items = [new MossItem { Caption = "i", Bbox = [.. grid.Split(',').Select(int.Parse)] }]
        };

        var root = JsonNode.Parse(MossLayoutSerializer.ToPixels(MossLayoutSerializer.Serialize(layout), (width, height)))!;

        string.Join(",", root["items"]![0]!["bbox"]!.AsArray()).Should().Be(pixels);
        root["bbox_coord_space"]!.ToString().Should().Be("abs_centralized");
        root["bbox_format"]!.ToString().Should().Be("yxyx");
    }

    [Fact]
    public void ToPixels_LeavesNativeBoxesAlone_AndNeedsASizeForTheOthers()
    {
        MossLayoutSerializer.ToPixels(Native, null).Should().Be(Native);
        var grid = MossLayoutSerializer.ToGrid(Native, (1024, 1024), out _);
        FluentActions.Invoking(() => MossLayoutSerializer.ToPixels(grid, null)).Should().Throw<MossLayoutException>();
    }

    [Theory]
    [InlineData("\"abs_centralized\"", "\"abs\"")]
    [InlineData("\"yxyx\"", "\"xyxy\"")]
    public void OtherBoxFormats_AreRefused(string from, string to) =>
        FluentActions.Invoking(() => MossLayoutSerializer.ToPixels(Native.Replace(from, to), (1024, 1024)))
            .Should().Throw<MossLayoutException>();

    [Fact]
    public void ToGrid_ReadsNativeBoxes_AndGoesBackToTheSamePlace()
    {
        var grid = MossLayoutSerializer.ToGrid(Native, (1024, 1024), out var complete);
        complete.Should().BeTrue();
        var layout = MossLayoutSerializer.Deserialize(grid);
        layout.Items[0].Bbox.Should().Equal(94, 125, 219, 875);
        MossLayoutSerializer.HoldsAllOf(grid, layout).Should().BeTrue();

        var back = JsonNode.Parse(MossLayoutSerializer.ToPixels(grid, (1024, 1024)))!["items"]![0]!["bbox"]!.AsArray();
        back.Select(v => v!.GetValue<int>()).Zip([-416, -384, -288, 384])
            .Should().OnlyContain(p => Math.Abs(p.First - p.Second) <= 1);
    }

    [Fact]
    public void ToGrid_SaysWhenBoxesDoNotFit_OrTheSizeIsUnknown()
    {
        MossLayoutSerializer.ToGrid(Native, (512, 512), out var fits);
        fits.Should().BeFalse();

        var without = MossLayoutSerializer.Deserialize(MossLayoutSerializer.ToGrid(Native, null, out var complete));
        complete.Should().BeFalse();
        without.Items.Should().HaveCount(2).And.OnlyContain(i => i.Bbox == null);
    }

    [Fact]
    public void HoldsAllOf_NoticesAFieldTheModelDoesNotKnow()
    {
        var grid = MossLayoutSerializer.ToGrid(Native.Replace("\"label\":\"text\"", "\"label\":\"text\",\"id\":7"), (1024, 1024), out _);
        MossLayoutSerializer.HoldsAllOf(grid, MossLayoutSerializer.Deserialize(grid)).Should().BeFalse();
    }

    [Fact]
    public void Detect_TellsTheFormatsApart()
    {
        LayoutFormats.Detect(Native).Should().Be(LayoutFormat.Moss);
        LayoutFormats.Detect(V4JsonPromptSerializer.Serialize(new V4JsonPrompt())).Should().Be(LayoutFormat.Ideogram);
        LayoutFormats.Detect("a red fox").Should().BeNull();
        LayoutFormats.Detect("{\"instruction_caption\":{}}").Should().BeNull();
        LayoutFormats.Detect("{\"items\":[1").Should().BeNull();
        LayoutFormats.Detect("{\"items\":[],\"items\":[],\"summary\":{}}").Should().BeNull();
        LayoutFormats.Detect("{\"items\":[],\"summary\":{\"caption\":\"a\",\"caption\":\"b\"}}").Should().BeNull();
        LayoutFormats.Mismatch(Native, LayoutFormat.Moss).Should().BeNull();
        LayoutFormats.Mismatch(Native, LayoutFormat.Ideogram).Should().Contain("MOSS").And.Contain("Edit structure");
    }

    [Fact]
    public void Validate_NamesWhatMossNeeds()
    {
        MossLayoutValidator.Validate(MossLayoutSerializer.Deserialize(MossLayoutSerializer.ToGrid(Native, (1024, 1024), out _)))
            .Should().BeEmpty();
        MossLayoutValidator.Validate(new MossLayout()).Should().HaveCount(2);
        MossLayoutValidator.Validate(new MossLayout
        {
            Caption = "c",
            Items =
            [
                new MossItem { Caption = "a" },
                new MossItem { Caption = "b", Bbox = [5, 5, 5, 9] },
                new MossItem { Label = "text", Caption = "c", Bbox = [0, 0, 9, 9], Palette = ["red"] }
            ]
        }).Should().HaveCount(4);
    }

    // --- Conversion ---

    [Fact]
    public void ToMoss_MergesTheProse_AndKeepsElementsBoxesAndPalettes()
    {
        var (layout, notes) = LayoutConversion.ToMoss(new V4JsonPrompt
        {
            HighLevelDescription = "A poster",
            StyleDescription = new StyleDescription
            {
                Medium = "photograph, poster", Photo = "35mm", Lighting = "dusk", ColorPalette = ["#112233"]
            },
            CompositionalDeconstruction = new CompositionalDeconstruction
            {
                Background = "navy sky.",
                Elements =
                [
                    new Element { Type = "obj", Desc = "lighthouse", Bbox = [1, 2, 3, 4], ColorPalette = ["#FFFFFF"] },
                    new Element { Type = "text", Desc = "headline", Text = "BEACON" }
                ]
            }
        });

        layout.Caption.Should().Be("A poster. Background: navy sky. Style: 35mm. Lighting: dusk.");
        layout.Meta.Should().Equal("photograph", "poster");
        layout.Palette.Should().Equal("#112233");
        layout.Items[0].Should().BeEquivalentTo(
            new MossItem { Label = "object", Caption = "lighthouse", Bbox = [1, 2, 3, 4], Palette = ["#FFFFFF"] });
        (layout.Items[1].Label, layout.Items[1].Text).Should().Be(("text", "BEACON"));
        notes.Should().Contain(n => n.StartsWith("Background, Style, Lighting"));
        notes.Should().Contain(n => n.StartsWith("1 element(s) without a box"));
    }

    [Fact]
    public void ToIdeogram_MapsTheSharedFields_AndSaysWhatIsLost()
    {
        var (caption, notes) = LayoutConversion.ToIdeogram(new MossLayout
        {
            Caption = "A poster", Canvas = "collage", Meta = ["photograph", "moody"],
            Palette = [.. Enumerable.Repeat("#112233", 20)],
            Items =
            [
                new MossItem { Label = "character", Caption = "a sailor", Tags = ["old"], Bbox = [1, 2, 3, 4] },
                new MossItem { Label = "text", Caption = "title", Text = "BEACON" }
            ]
        });

        caption.HighLevelDescription.Should().Be("A poster");
        (caption.StyleDescription!.Medium, caption.StyleDescription.Photo, caption.StyleDescription.ArtStyle)
            .Should().Be(("photograph", "moody", null));
        caption.StyleDescription.ColorPalette.Should().HaveCount(16);
        var elements = caption.CompositionalDeconstruction.Elements;
        (elements[0].Type, elements[0].Desc).Should().Be(("obj", "a sailor (old)"));
        elements[0].Bbox.Should().Equal(1, 2, 3, 4);
        (elements[1].Type, elements[1].Text).Should().Be(("text", "BEACON"));
        foreach (var part in new[] { "collage", "Characters", "tags", "Palettes", "Background" })
            notes.Should().Contain(n => n.Contains(part));

        // Only the background is left to fill in.
        V4JsonPromptValidator.Validate(caption).Should().ContainSingle().Which.Should().Contain("Background");
    }
}

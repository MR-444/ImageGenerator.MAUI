using FluentAssertions;
using ImageGenerator.MAUI.Core.Application.Interfaces;
using ImageGenerator.MAUI.Core.Domain.ComfyUi;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Core.Domain.Layout;
using ImageGenerator.MAUI.Core.Domain.ValueObjects;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Shared.Constants;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ImageGenerator.MAUI.Tests.ViewModels;

/// <summary>The structure editor and Generate with a MOSS workflow, and the conversion between the formats.</summary>
public class IdeogramStructureEditorMossTests
{
    private const string IdeogramJson =
        "{\"high_level_description\":\"A poster\",\"style_description\":{\"medium\":\"poster\",\"art_style\":\"art deco\"}," +
        "\"compositional_deconstruction\":{\"background\":\"navy sky\",\"elements\":[" +
        "{\"type\":\"obj\",\"bbox\":[100,200,300,400],\"desc\":\"a lighthouse\"}]}}";

    private const string GridJson =
        "{\"summary\":{\"meta\":[\"poster\"],\"canvas\":\"single\",\"caption\":\"A poster\",\"palette\":[\"#112233\"]},\"items\":[" +
        "{\"label\":\"character\",\"caption\":\"a sailor\",\"tags\":[\"old\"],\"bbox\":[100,200,300,400]}," +
        "{\"label\":\"text\",\"caption\":\"title\",\"text\":\"BEACON\",\"bbox\":[0,0,100,1000]}]," +
        "\"bbox_coord_space\":\"relative_1000\",\"bbox_format\":\"yxyx\"}";

    private const string PixelJson =
        "{\"summary\":{\"caption\":\"A poster\"},\"items\":[{\"label\":\"object\",\"caption\":\"a\",\"bbox\":[-512,-512,0,0]}]," +
        "\"bbox_coord_space\":\"abs_centralized\",\"bbox_format\":\"yxyx\"}";

    private readonly Mock<IJobRunner> _jobs = new();
    private readonly Mock<IJsonPromptFileService> _files = new();
    private readonly List<string> _questions = [];

    private GeneratorViewModel Generator(bool moss, ComfyUiOutputSize? size = null)
    {
        var probe = new Mock<IComfyUiCheckpointService>();
        probe.Setup(p => p.GetWorkflowMossSlotAsync("moss", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComfyUiMossSlot(size ?? new ComfyUiOutputSize(1024, 1024)));
        var generator = new GeneratorViewModel(_jobs.Object, TestCoordinators.Tokens(),
            TestCoordinators.Settings(new Mock<IUiStateStore>().Object), new Mock<ICivitaiPostingService>().Object,
            new Mock<IUiStateStore>().Object, new Mock<IModelCatalogCoordinator>().Object, ModelDescriptorRegistry.Default(),
            new Mock<IPromptBatchParser>().Object, probe.Object, new Mock<IGalleryService>().Object,
            NullLogger<GeneratorViewModel>.Instance);
        generator.ProviderFilter.SelectedModel = new ModelOption("test",
            ModelConstants.ComfyUi.PrefixSlash + (moss ? "moss" : "ideogram"), ProviderConstants.ComfyUi);
        return generator;
    }

    private IdeogramStructureEditorViewModel Editor(GeneratorViewModel generator, bool convert = true) =>
        new(_files.Object, Mock.Of<IFileLauncher>(), NullLogger<IdeogramStructureEditorViewModel>.Instance, generator)
        {
            Confirm = (title, message, _, _) =>
            {
                _questions.Add(title + "\n" + message);
                return Task.FromResult(convert);
            }
        };

    [Fact]
    public async Task MossLayout_LoadsWithoutAQuestion_AndIsWrittenBackTheSame()
    {
        var generator = Generator(moss: true);
        var sut = Editor(generator);
        (await sut.LoadAsync(GridJson)).Should().BeTrue();

        _questions.Should().BeEmpty();
        (sut.IsMoss, sut.HighLevelDescription, sut.StyleTags, sut.CanvasType).Should().Be((true, "A poster", "poster", "single"));
        sut.Elements[0].IsCharacter.Should().BeTrue();
        sut.HasUnsavedEdits.Should().BeFalse();
        sut.CanvasNote.Should().Contain("1024 × 1024");

        MossLayoutSerializer.HoldsAllOf(GridJson, sut.BuildMossLayout()).Should().BeTrue();
        LayoutFormats.Detect(sut.JsonPreview).Should().Be(LayoutFormat.Moss);
    }

    [Fact]
    public async Task IdeogramCaption_OnAMossModel_IsConvertedAfterTheQuestion_AndThePromptWaitsForApply()
    {
        var generator = Generator(moss: true);
        generator.Parameters.Prompt = IdeogramJson;
        var sut = Editor(generator);

        (await sut.LoadAsync(IdeogramJson)).Should().BeTrue();

        _questions.Should().ContainSingle().Which.Should()
            .StartWith("Convert this Ideogram prompt to MOSS?").And.Contain("Background, Style").And.Contain("until you click Apply");
        sut.HighLevelDescription.Should().Be("A poster. Background: navy sky. Style: art deco.");
        sut.StyleTags.Should().Be("poster");
        sut.BuildMossLayout().Items.Should().ContainSingle().Which.Bbox.Should().Equal(100, 200, 300, 400);
        generator.Parameters.Prompt.Should().Be(IdeogramJson);
        sut.UndoCommand.CanExecute(null).Should().BeFalse();
        MossLayoutValidator.Validate(sut.BuildMossLayout()).Should().BeEmpty();
    }

    [Fact]
    public async Task DeclinedConversion_LoadsNothing_AndLosesNothing()
    {
        var generator = Generator(moss: true);
        generator.Parameters.Prompt = IdeogramJson;
        generator.Navigation.PendingEditorPicture = new EditorPicture("a.png", 10, 10);
        var sut = Editor(generator, convert: false);

        (await sut.LoadAsync(IdeogramJson)).Should().BeFalse();

        sut.Elements.Should().BeEmpty();
        sut.HasUnsavedEdits.Should().BeFalse("the page closes without another question");
        generator.Navigation.PendingEditorPicture.Should().BeNull();
        generator.Parameters.Prompt.Should().Be(IdeogramJson);
    }

    [Fact]
    public async Task MossLayout_OnAnIdeogramModel_IsConverted()
    {
        var sut = Editor(Generator(moss: false));
        (await sut.LoadAsync(GridJson)).Should().BeTrue();

        _questions.Should().ContainSingle().Which.Should().StartWith("Convert this MOSS prompt to Ideogram?")
            .And.Contain("dropped").And.Contain("Background");
        sut.IsMoss.Should().BeFalse();
        var elements = sut.BuildModel().CompositionalDeconstruction.Elements;
        (elements[0].Type, elements[0].Desc).Should().Be(("obj", "a sailor (old)"));
        elements[1].Bbox.Should().Equal(0, 0, 100, 1000);
    }

    [Fact]
    public async Task PixelBoxes_AreConvertedWithThePicturesSize_AndLeftOutWithoutOne()
    {
        var generator = Generator(moss: false);
        generator.Navigation.PendingEditorPicture = new EditorPicture("a.png", 1024, 1024);
        var withPicture = Editor(generator);
        await withPicture.LoadAsync(PixelJson);
        withPicture.BuildModel().CompositionalDeconstruction.Elements[0].Bbox.Should().Equal(0, 0, 500, 500);
        _questions[0].Should().Contain("1024 × 1024");

        var without = Editor(Generator(moss: false));
        await without.LoadAsync(PixelJson);
        without.Elements[0].HasBbox.Should().BeFalse();
        _questions[1].Should().Contain("left out");
    }

    [Fact]
    public async Task PixelBoxes_OnAMossModel_UseTheWorkflowsSize()
    {
        var sut = Editor(Generator(moss: true));
        await sut.LoadAsync(PixelJson);
        _questions.Should().BeEmpty();
        sut.BuildMossLayout().Items[0].Bbox.Should().Equal(0, 0, 500, 500);
    }

    [Fact]
    public async Task Save_ExportsPixelBoxes()
    {
        string? saved = null;
        _files.Setup(f => f.SaveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string json, CancellationToken _) => saved = json).ReturnsAsync("x.json");
        var sut = Editor(Generator(moss: true));
        await sut.LoadAsync(GridJson);
        await sut.SaveToFileCommand.ExecuteAsync(null);
        MossLayoutSerializer.HasPixelBoxes(saved!).Should().BeTrue();
    }

    [Fact]
    public async Task Undo_CoversTheMossFields()
    {
        var sut = Editor(Generator(moss: true));
        await sut.LoadAsync(GridJson);
        var before = sut.JsonPreview;
        sut.CanvasType = "collage";
        sut.StyleTags = "anime";
        sut.Elements[0].IsCharacter = false;
        sut.Elements[0].TagsText = "young";
        for (var i = 0; i < 4; i++)
        {
            sut.JsonPreview.Should().NotBe(before);
            sut.UndoCommand.Execute(null);
        }
        sut.JsonPreview.Should().Be(before);
        sut.UndoCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task DrawnCharacter_GetsItsLabel()
    {
        var sut = Editor(Generator(moss: true));
        await sut.LoadAsync(null);
        sut.NewBoxType = "Character";
        sut.CanvasPointerPressed(10, 10, 500, 500);
        sut.CanvasPointerDragged(100, 100, 500, 500);
        sut.CanvasPointerReleased();
        sut.BuildMossLayout().Items.Should().ContainSingle().Which.Label.Should().Be("character");
    }

    [Theory]
    [InlineData(true, IdeogramJson, true)]
    [InlineData(false, GridJson, true)]
    [InlineData(true, GridJson, false)]
    [InlineData(false, IdeogramJson, false)]
    [InlineData(true, "a red fox", false)]
    public async Task Generate_RefusesJsonOfTheOtherFormat(bool moss, string prompt, bool refused)
    {
        var generator = Generator(moss);
        generator.Parameters.Prompt = prompt;
        await generator.GenerateImageCommand.ExecuteAsync(null);

        generator.Queue.Jobs.Should().HaveCount(refused ? 0 : 1);
        if (refused) generator.StatusMessage.Should().Contain("Edit structure");
        generator.SupportsMutation.Should().Be(!moss);
    }
}

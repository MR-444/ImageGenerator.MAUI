using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.Ideogram;
using ImageGenerator.MAUI.Infrastructure.External.Anthropic;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using ImageGenerator.MAUI.Presentation.ViewModels;
using ImageGenerator.MAUI.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ImageGenerator.MAUI.Tests.ViewModels;

/// <summary>
/// Drawing, stacking, duplicating, nudging and undo. The canvas is 500x500 pixels, so one pixel is
/// two grid units.
/// </summary>
public class IdeogramStructureEditorDrawingTests
{
    // Two large boxes on top of each other and a small one on top of both. Everything right of x=800 is empty.
    private const string StackJson =
        "{\"high_level_description\":\"A poster\",\"compositional_deconstruction\":{\"background\":\"sky\",\"elements\":[" +
        "{\"type\":\"obj\",\"bbox\":[100,100,700,700],\"desc\":\"bottom\"}," +
        "{\"type\":\"obj\",\"bbox\":[100,100,700,700],\"desc\":\"middle\"}," +
        "{\"type\":\"text\",\"bbox\":[300,300,500,500],\"text\":\"TOP\",\"desc\":\"top\",\"color_palette\":[\"#FFFFFF\"]}]}}";

    private DateTime _now = new(2026, 1, 1);

    private IdeogramStructureEditorViewModel Load(IEnrichRegionsLlmService? enrich = null)
    {
        var store = EmptyUiStateStore.New();
        store.Setup(s => s.LoadLlmModel(ModelRole.Enrich, ModelProvider.Local)).Returns("llama3.1");
        var sut = new IdeogramStructureEditorViewModel(
            Mock.Of<IJsonPromptFileService>(), Mock.Of<IFileLauncher>(),
            NullLogger<IdeogramStructureEditorViewModel>.Instance,
            enrich is null ? null : BareGenerator.New(), enrich, enrich is null ? null : store.Object)
        {
            HistoryClock = () => _now
        };
        sut.LoadFromJson(StackJson);
        return sut;
    }

    private static void Press(IdeogramStructureEditorViewModel sut, float x, float y, bool drawOver = false) =>
        sut.CanvasPointerPressed(x, y, 500, 500, drawOver);

    private static void Drag(IdeogramStructureEditorViewModel sut, float x, float y) =>
        sut.CanvasPointerDragged(x, y, 500, 500);

    private static void Click(IdeogramStructureEditorViewModel sut, float x, float y)
    {
        Press(sut, x, y);
        sut.CanvasPointerReleased();
    }

    private static int[] Box(ElementItemViewModel e) => [e.YMin, e.XMin, e.YMax, e.XMax];

    private static string Order(IdeogramStructureEditorViewModel sut) =>
        string.Join(",", sut.Elements.Select(e => e.Desc));

    // --- Drawing ---

    [Theory]
    [InlineData("Object", "obj")]
    [InlineData("Text", "text")]
    public void DragOnEmptyCanvas_DrawsABoxOfTheChosenType(string choice, string type)
    {
        var sut = Load();
        sut.NewBoxType = choice;

        Press(sut, 490, 450);
        Drag(sut, 420, 400);
        sut.DraftBox.Should().Equal(800, 840, 900, 980);
        sut.Elements.Should().HaveCount(3, "the element appears on release");
        sut.CanvasPointerReleased();

        sut.DraftBox.Should().BeNull();
        sut.Elements.Should().HaveCount(4);
        sut.SelectedElement.Should().BeSameAs(sut.Elements[3]);
        sut.SelectedElement!.Type.Should().Be(type);
        Box(sut.SelectedElement).Should().Equal(800, 840, 900, 980);
    }

    [Theory]
    [InlineData(450, 450)] // a click
    [InlineData(454, 453)] // a shaky click
    [InlineData(490, 453)] // a line
    public void TinyDragOnEmptyCanvas_DrawsNothing_AndKeepsTheSelection(float toX, float toY)
    {
        var sut = Load();
        var selected = sut.SelectedElement;

        Press(sut, 450, 450);
        Drag(sut, toX, toY);
        sut.CanvasPointerReleased();

        sut.Elements.Should().HaveCount(3);
        sut.SelectedElement.Should().BeSameAs(selected);
        sut.UndoCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Threshold_IsAlsoInPixels()
    {
        var sut = Load();
        // 20 grid units on a 200 px canvas are only 4 px.
        sut.CanvasPointerPressed(180, 180, 200, 200);
        sut.CanvasPointerDragged(185, 185, 200, 200);
        sut.DraftBox.Should().BeNull();
    }

    [Fact]
    public void DrawOver_DrawsOnTopOfOtherBoxes()
    {
        var sut = Load();
        Press(sut, 100, 100, drawOver: true);
        Drag(sut, 200, 200);
        sut.CanvasPointerReleased();

        Box(sut.Elements[3]).Should().Equal(200, 200, 400, 400);
        Box(sut.Elements[0]).Should().Equal(100, 100, 700, 700);
    }

    [Fact]
    public void CancelledDrawing_AddsNothing()
    {
        var sut = Load();
        Press(sut, 420, 420);
        Drag(sut, 480, 480);
        sut.CanvasPointerCancelled();
        sut.CanvasPointerReleased();

        sut.Elements.Should().HaveCount(3);
        sut.DraftBox.Should().BeNull();
    }

    // --- Edge handles ---

    [Fact]
    public void EdgeHandle_MovesOnlyItsEdge()
    {
        var sut = Load();
        sut.SelectedElement = sut.Elements[0];

        // The middle of the right edge: grid x700, y400.
        Press(sut, 350, 200);
        Drag(sut, 400, 300);
        sut.CanvasPointerReleased();
        Box(sut.Elements[0]).Should().Equal(100, 100, 700, 800);

        // The middle of the top edge, dragged past the bottom.
        Press(sut, 225, 50);
        Drag(sut, 100, 480);
        Box(sut.Elements[0]).Should().Equal(700 - IdeogramStructureEditorViewModel.MinBoxSize, 100, 700, 800);
    }

    // --- Stacked boxes ---

    [Fact]
    public void ClickingAgain_GoesThroughTheStack()
    {
        var sut = Load();
        sut.SelectedElement = null;

        string Next() { Click(sut, 180, 180); return sut.SelectedElement!.Desc; }

        new[] { Next(), Next(), Next(), Next() }.Should().Equal("top", "middle", "bottom", "top");
    }

    [Fact]
    public void DraggingACoveredSelectedBox_MovesIt_AndKeepsItSelected()
    {
        var sut = Load();
        sut.SelectedElement = sut.Elements[0];

        Press(sut, 180, 180);
        Drag(sut, 190, 180);
        sut.CanvasPointerReleased();

        sut.SelectedElement.Should().BeSameAs(sut.Elements[0]);
        Box(sut.Elements[0]).Should().Equal(100, 120, 700, 720);
        Box(sut.Elements[1]).Should().Equal(100, 100, 700, 700);
        Box(sut.Elements[2]).Should().Equal(300, 300, 500, 500);
    }

    [Fact]
    public void ShakyClick_DoesNotMoveTheBox()
    {
        var sut = Load();
        sut.SelectedElement = sut.Elements[0];
        Press(sut, 80, 80);
        Drag(sut, 82, 81);
        sut.CanvasPointerReleased();
        Box(sut.Elements[0]).Should().Equal(100, 100, 700, 700);
    }

    // --- Order, duplicate, nudge ---

    [Fact]
    public void ForwardAndBackward_ChangeTheOrder_AndStopAtTheEnds()
    {
        var sut = Load();
        sut.SendBackwardCommand.CanExecute(null).Should().BeFalse();

        sut.BringForwardCommand.Execute(null);
        Order(sut).Should().Be("middle,bottom,top");
        sut.SelectedElement!.Desc.Should().Be("bottom");
        sut.SendBackwardCommand.CanExecute(null).Should().BeTrue();

        sut.BringForwardCommand.Execute(null);
        sut.BringForwardCommand.CanExecute(null).Should().BeFalse();
        sut.SendBackwardCommand.Execute(null);
        Order(sut).Should().Be("middle,bottom,top");
    }

    [Fact]
    public void Duplicate_CopiesEverything_AndLiesAboveTheOriginal()
    {
        var sut = Load();
        sut.SelectedElement = sut.Elements[1];
        sut.DuplicateSelectedElementCommand.Execute(null);
        Order(sut).Should().Be("bottom,middle,middle,top");
        sut.SelectedElement.Should().BeSameAs(sut.Elements[2]);
        Box(sut.Elements[2]).Should().Equal(130, 130, 730, 730);

        sut.SelectedElement = sut.Elements[3];
        sut.DuplicateSelectedElementCommand.Execute(null);
        var copy = sut.Elements[4];
        (copy.Type, copy.Text, copy.Desc, copy.PaletteText).Should().Be(("text", "TOP", "top", "#FFFFFF"));
        copy.Desc = "changed";
        sut.Elements[3].Desc.Should().Be("top");
    }

    [Fact]
    public void Duplicate_AtTheEdge_MovesInwards()
    {
        var sut = Load();
        (sut.SelectedElement!.YMax, sut.SelectedElement.XMax) = (1000, 1000);
        sut.DuplicateSelectedElementCommand.Execute(null);
        Box(sut.SelectedElement).Should().Equal(70, 70, 970, 970);
    }

    [Fact]
    public void Nudge_KeepsTheSize_AndStopsAtTheEdge()
    {
        var sut = Load();
        sut.NudgeSelected(1, -10);
        Box(sut.SelectedElement!).Should().Equal(90, 101, 690, 701);
        sut.NudgeSelected(-500, 0);
        Box(sut.SelectedElement!).Should().Equal(90, 0, 690, 600);

        sut.SelectedElement!.HasBbox = false;
        sut.NudgeSelected(10, 10);
        sut.SelectedElement.XMin.Should().Be(0);
        sut.SelectedElement = null;
        sut.Invoking(s => s.NudgeSelected(1, 1)).Should().NotThrow();
    }

    [Fact]
    public void Nudge_KeepsAnInvertedBoxAsItIs()
    {
        var sut = Load();
        (sut.SelectedElement!.XMin, sut.SelectedElement.XMax) = (300, 100);
        sut.NudgeSelected(-500, 0);
        Box(sut.SelectedElement).Should().Equal(100, 200, 700, 0);
        sut.NudgeSelected(5000, 0);
        Box(sut.SelectedElement).Should().Equal(100, 1000, 700, 800);
    }

    // --- Undo ---

    [Fact]
    public void ALoadedCaption_HasNothingToUndo()
    {
        var sut = Load();
        sut.UndoCommand.CanExecute(null).Should().BeFalse();
        sut.SelectedElement = sut.Elements[2];
        sut.UndoCommand.CanExecute(null).Should().BeFalse("selecting changes nothing");
    }

    [Fact]
    public void Undo_TakesBackEachAction_AndRedoRepeatsIt()
    {
        var sut = Load();
        var before = sut.JsonPreview;
        List<string> states = [before];

        void Do(Action action)
        {
            action();
            _now += TimeSpan.FromMinutes(1);
            states.Add(sut.JsonPreview);
        }

        Do(() => { Press(sut, 420, 420); Drag(sut, 450, 450); Drag(sut, 480, 480); sut.CanvasPointerReleased(); });
        Do(() => { Press(sut, 450, 450); Drag(sut, 430, 430); Drag(sut, 420, 420); sut.CanvasPointerReleased(); });
        Do(() => sut.DuplicateSelectedElementCommand.Execute(null));
        Do(() => sut.SendBackwardCommand.Execute(null));
        Do(() => sut.NudgeSelected(-5, 0));
        Do(() => sut.DeleteSelectedElementCommand.Execute(null));
        Do(() => sut.SelectedElement!.HasBbox = false);
        Do(() => sut.Background = "night");
        Do(() => sut.AddPickerColorToStyleCommand.Execute(null));
        states.Zip(states.Skip(1)).Should().OnlyContain(s => s.First != s.Second);

        for (var i = states.Count - 2; i >= 0; i--)
        {
            sut.UndoCommand.Execute(null);
            sut.JsonPreview.Should().Be(states[i], "undo {0}", i);
        }
        sut.UndoCommand.CanExecute(null).Should().BeFalse();

        for (var i = 1; i < states.Count; i++)
        {
            sut.RedoCommand.Execute(null);
            sut.JsonPreview.Should().Be(states[i], "redo {0}", i);
        }
        sut.RedoCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Undo_BringsBackTheDeletedElement_Selected()
    {
        var sut = Load();
        var deleted = sut.SelectedElement = sut.Elements[1];
        sut.DeleteSelectedElementCommand.Execute(null);
        sut.UndoCommand.Execute(null);

        Order(sut).Should().Be("bottom,middle,top");
        sut.SelectedElement.Should().BeSameAs(deleted);
        sut.Elements.Should().ContainSingle(e => e.IsSelected);

        // The row is live again: its edits are still noticed.
        deleted!.Desc = "edited";
        sut.JsonPreview.Should().Contain("edited");
        sut.UndoCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void TypingAndHeldArrows_AreOneStepEach()
    {
        var sut = Load();
        foreach (var text in new[] { "n", "ni", "nig", "night" }) sut.Background = text;
        for (var i = 0; i < 5; i++) sut.NudgeSelected(1, 0);

        sut.UndoCommand.Execute(null);
        sut.Background.Should().Be("night");
        Box(sut.Elements[0]).Should().Equal(100, 100, 700, 700);
        sut.UndoCommand.Execute(null);
        sut.Background.Should().Be("sky");
        sut.UndoCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void UndoingEverything_LeavesNothingUnsaved()
    {
        var sut = Load();
        sut.NudgeSelected(10, 0);
        sut.HasUnsavedEdits.Should().BeTrue();
        sut.UndoCommand.Execute(null);
        sut.HasUnsavedEdits.Should().BeFalse();
    }

    [Fact]
    public void LineBreaksRewrittenByATextBox_AreNoEdit()
    {
        var sut = Load();
        sut.Background = "a\nb";
        sut.SelectedElement!.Desc = "c\nd";
        sut.SelectedElement.Text = "e\nf";
        var raised = 0;
        sut.PropertyChanged += (_, _) => raised++;

        sut.Background = "a\rb";
        sut.SelectedElement.Desc = "c\rd";
        sut.SelectedElement.Text = "e\r\nf";

        raised.Should().Be(0);
        sut.SelectedElement.Desc.Should().Be("c\nd");
    }

    // --- Enrich ---

    [Fact]
    public async Task AcceptEnrich_FollowsTheElements_WhenTheListChangedMeanwhile_AndIsOneStep()
    {
        var enrich = new Mock<IEnrichRegionsLlmService>();
        enrich.Setup(s => s.EnrichAsync(It.IsAny<V4JsonPrompt>(), It.IsAny<LlmTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V4JsonPrompt p, LlmTarget _, CancellationToken _) =>
            {
                var answer = V4JsonPromptSerializer.Deserialize(V4JsonPromptSerializer.Serialize(p));
                foreach (var e in answer.CompositionalDeconstruction.Elements) e.Desc += "+";
                return LlmVariantResult.Ok(answer, "Enriched");
            });
        var sut = Load(enrich.Object);
        await sut.EnrichFromLayoutCommand.ExecuteAsync(null);
        sut.HasEnrichPreview.Should().BeTrue();

        sut.BringForwardCommand.Execute(null);
        sut.AcceptEnrichCommand.Execute(null);

        Order(sut).Should().Be("middle+,bottom+,top+");
        sut.UndoCommand.Execute(null);
        Order(sut).Should().Be("middle,bottom,top");
    }
}

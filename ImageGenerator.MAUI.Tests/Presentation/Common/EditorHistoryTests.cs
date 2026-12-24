using FluentAssertions;
using ImageGenerator.MAUI.Presentation.Common;

namespace ImageGenerator.MAUI.Tests.Presentation.Common;

public class EditorHistoryTests
{
    private DateTime _now = new(2026, 1, 1);
    private readonly EditorHistory<string> _sut;

    public EditorHistoryTests() => _sut = new EditorHistory<string>("a", () => _now);

    [Fact]
    public void UndoAndRedo_WalkThroughTheStates()
    {
        _sut.Record("b");
        _sut.Record("c");

        _sut.Undo().Should().Be("b");
        _sut.Undo().Should().Be("a");
        _sut.Undo().Should().BeNull();
        _sut.Redo().Should().Be("b");
        _sut.Redo().Should().Be("c");
        _sut.Redo().Should().BeNull();
    }

    [Fact]
    public void Record_AfterUndo_DropsWhatCouldBeRedone()
    {
        _sut.Record("b");
        _sut.Undo();
        _sut.Record("c");

        _sut.CanRedo.Should().BeFalse();
        _sut.Undo().Should().Be("a");
    }

    [Fact]
    public void Record_SameState_IsNoStep()
    {
        _sut.Record("a");
        _sut.CanUndo.Should().BeFalse();
    }

    [Fact]
    public void Record_SameKeyInQuickSuccession_IsOneStep_UntilAPauseOrAnotherKey()
    {
        _sut.Record("b", "x");
        _sut.Record("c", "x");
        _now += EditorHistory<string>.MergeWindow + TimeSpan.FromMilliseconds(1);
        _sut.Record("d", "x");
        _sut.Record("e", "y");

        _sut.Undo().Should().Be("d");
        _sut.Undo().Should().Be("c");
        _sut.Undo().Should().Be("a");
    }

    [Fact]
    public void Record_SameKeyAfterUndo_StartsANewStep()
    {
        _sut.Record("b", "x");
        _now += TimeSpan.FromMinutes(1);
        _sut.Record("c", "x");
        _sut.Undo();
        _sut.Record("d", "x");

        _sut.Undo().Should().Be("b");
    }

    [Fact]
    public void Step_CollectsItsChanges_HoweverLongItTakes()
    {
        _sut.BeginStep();
        _sut.Record("b");
        _now += TimeSpan.FromMinutes(1);
        _sut.Record("c", "x");
        _sut.EndStep();

        _sut.Undo().Should().Be("a");
        _sut.CanUndo.Should().BeFalse();
    }

    [Fact]
    public void Step_EndingWhereItBegan_LeavesNothingToUndo()
    {
        _sut.Record("z");
        _sut.BeginStep();
        _sut.Record("b");
        _sut.Record("z");
        _sut.EndStep();

        _sut.Undo().Should().Be("a");
    }

    [Fact]
    public void KeyedSteps_Merge_ButNotIntoAnOlderStepOnceTheyCancelledOut()
    {
        void Step(string state)
        {
            _sut.BeginStep("nudge");
            _sut.Record(state);
            _sut.EndStep();
        }

        _sut.Record("z");
        Step("b");
        Step("z");
        Step("c");
        Step("d");

        _sut.Undo().Should().Be("z");
        _sut.Undo().Should().Be("a");
    }

    [Fact]
    public void Record_KeepsALimitedNumberOfSteps()
    {
        for (var i = 0; i < EditorHistory<string>.MaxSteps + 5; i++) _sut.Record($"s{i}");

        var steps = 0;
        while (_sut.Undo() is not null) steps++;

        steps.Should().Be(EditorHistory<string>.MaxSteps);
        _sut.Current.Should().Be("s4");
    }
}

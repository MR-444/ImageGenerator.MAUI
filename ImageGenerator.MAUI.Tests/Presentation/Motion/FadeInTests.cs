using FluentAssertions;
using ImageGenerator.MAUI.Presentation.Motion;

namespace ImageGenerator.MAUI.Tests.Presentation.Motion;

/// <summary>Whatever happens around the fade, the picture must end up fully visible.</summary>
public class FadeInTests
{
    private readonly List<Action> _running = [];
    private double _opacity = 1;
    private int _aborts;

    private FadeIn Create(bool animations = true, Action<Action>? animate = null) => new(
        value => _opacity = value,
        animate ?? (finished =>
        {
            _opacity = 0.3;
            _running.Add(finished);
        }),
        () => _aborts++,
        () => animations);

    [Fact]
    public void LoadedPicture_FadesInOnce()
    {
        var sut = Create();
        var source = new object();

        sut.Loaded(source);
        _opacity.Should().Be(0.3);
        _running.Single()();
        _opacity.Should().Be(1);

        sut.Loaded(source);
        _running.Should().ContainSingle("the same picture does not fade again");
        _opacity.Should().Be(1);
    }

    [Fact]
    public void AnimationsOff_OrNoSource_StaysVisible()
    {
        Create(animations: false).Loaded(new object());
        Create().Loaded(null);

        _running.Should().BeEmpty();
        _opacity.Should().Be(1);
    }

    [Fact]
    public void NewPictureMidFade_ResetsTheOpacity_AndTheOldFadeNoLongerCounts()
    {
        var sut = Create();
        sut.Loaded(new object());
        var aborts = _aborts;

        sut.ShowNow();
        _aborts.Should().Be(aborts + 1);
        _opacity.Should().Be(1);

        sut.Loaded(new object());
        _running[0]();
        _opacity.Should().Be(0.3, "the first fade must not end the second one");
        _running[1]();
        _opacity.Should().Be(1);
    }

    [Fact]
    public void AnimationThatCannotStart_LeavesThePictureVisible()
    {
        Create(animate: _ => throw new InvalidOperationException("no animation manager")).Loaded(new object());
        _opacity.Should().Be(1);
    }
}

using FluentAssertions;
using ImageGenerator.MAUI.Presentation.Drawing;

namespace ImageGenerator.MAUI.Tests.Presentation.Drawing;

public class EmberFlameTests
{
    private readonly EmberFlame _sut = new(new Random(1));

    private void Run(float seconds)
    {
        for (var t = 0f; t < seconds; t += 0.033f) _sut.Advance(0.033f);
    }

    [Fact]
    public void Sparks_RiseAndBurnOut_AndNeverPileUp()
    {
        Run(1);
        var spark = _sut.Sparks[0];
        var before = spark.Y;
        _sut.Advance(0.033f);
        spark.Y.Should().BeLessThan(before);

        Run(60);
        _sut.Sparks.Count.Should().BeInRange(3, 30);
        _sut.Sparks.Should().OnlyContain(s => s.Age < s.Life);
    }

    [Fact]
    public void FiveQuickClicks_Flare_SlowOnesDoNot()
    {
        for (var i = 0; i < 8; i++)
        {
            _sut.Click().Should().BeFalse();
            Run(2);
        }
        _sut.Heat.Should().Be(0);

        Enumerable.Range(0, 5).Select(_ => _sut.Click()).Should().Equal(false, false, false, false, true);
        _sut.Heat.Should().Be(1);
        for (var i = 0; i < 10; i++) _sut.Flare();
        _sut.Sparks.Should().HaveCount(EmberFlame.MaxSparks);

        Run(4);
        _sut.Heat.Should().Be(0);
    }

    [Fact]
    public void LongGap_DoesNotJump_AndResetIsTheIconAtRest()
    {
        _sut.Advance(3600);
        _sut.Time.Should().BeLessThan(0.2f);
        _sut.Flare();
        _sut.Reset();
        (_sut.Time, _sut.Heat, _sut.Sparks.Count).Should().Be((0f, 0f, 0));
    }
}

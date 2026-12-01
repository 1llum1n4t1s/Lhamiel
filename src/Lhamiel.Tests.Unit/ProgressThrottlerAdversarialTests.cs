using Lhamiel.Util;
using Xunit;

namespace Lhamiel.Tests.Unit;

/// <summary>
/// ProgressThrottler.ShouldReport のテスト。時刻は注入した偽の時計で進め、間隔の境界を決定的に確かめる。
/// 0% と 100% は常に報告し、中間値は単調増加かつ間隔以上空いたときだけ報告する。
/// </summary>
public class ProgressThrottlerAdversarialTests
{
    private const long StartTick = 10_000;

    private sealed class FakeClock
    {
        public long Now { get; set; } = StartTick;
    }

    private static (ProgressThrottler Throttler, FakeClock Clock) Setup(int reportIntervalMs)
    {
        var clock = new FakeClock();
        return (new ProgressThrottler(reportIntervalMs, () => clock.Now), clock);
    }

    // === 間隔 ===

    [Fact]
    public void AFirstIntermediateValue()
    {
        var (throttler, _) = Setup(100);

        Assert.True(throttler.ShouldReport(10));
    }

    [Fact]
    public void AnUpdateOneMillisecondBeforeTheInterval()
    {
        var (throttler, clock) = Setup(100);
        throttler.ShouldReport(10);

        clock.Now = StartTick + 99;

        Assert.False(throttler.ShouldReport(11));
    }

    [Fact]
    public void AnUpdateExactlyAtTheInterval()
    {
        var (throttler, clock) = Setup(100);
        throttler.ShouldReport(10);

        clock.Now = StartTick + 100;

        Assert.True(throttler.ShouldReport(11));
    }

    [Fact]
    public void AnUpdateAfterASuppressedOne_CountsTheIntervalFromTheLastReport()
    {
        var (throttler, clock) = Setup(100);
        throttler.ShouldReport(10);
        clock.Now = StartTick + 60;
        throttler.ShouldReport(11);

        clock.Now = StartTick + 100;

        Assert.True(throttler.ShouldReport(12));
    }

    [Fact]
    public void AnIntermediateValueInsideTheIntervalOfABoundaryReport()
    {
        var (throttler, clock) = Setup(100);
        throttler.ShouldReport(0);

        clock.Now = StartTick + 99;

        Assert.False(throttler.ShouldReport(1));
    }

    [Fact]
    public void ZeroIntervalReportsEveryIncreasingValue()
    {
        var (throttler, _) = Setup(0);

        var reported = new[] { throttler.ShouldReport(1), throttler.ShouldReport(2), throttler.ShouldReport(3) };

        Assert.Equal([true, true, true], reported);
    }

    [Fact]
    public void TheDefaultClockSuppressesAnUpdateRightAfterTheFirst()
    {
        var throttler = new ProgressThrottler(60_000);

        var reported = new[] { throttler.ShouldReport(10), throttler.ShouldReport(11) };

        Assert.Equal([true, false], reported);
    }

    // === 境界値 ===

    [Fact]
    public void ZeroPercentRepeatedly()
    {
        var (throttler, _) = Setup(100);

        var reported = new[] { throttler.ShouldReport(0), throttler.ShouldReport(0), throttler.ShouldReport(0) };

        Assert.Equal([true, true, true], reported);
    }

    [Fact]
    public void HundredPercentRepeatedly()
    {
        var (throttler, _) = Setup(100);

        var reported = new[] { throttler.ShouldReport(100), throttler.ShouldReport(100), throttler.ShouldReport(100) };

        Assert.Equal([true, true, true], reported);
    }

    [Fact]
    public void ANegativePercentIsABoundary()
    {
        var (throttler, _) = Setup(100);

        Assert.True(throttler.ShouldReport(-5));
    }

    [Fact]
    public void APercentAboveHundredIsABoundary()
    {
        var (throttler, _) = Setup(100);

        Assert.True(throttler.ShouldReport(150));
    }

    // === 単調増加 ===

    [Fact]
    public void ADecreasedPercentage()
    {
        var (throttler, _) = Setup(0);

        var reported = new[]
        {
            throttler.ShouldReport(50), throttler.ShouldReport(30), throttler.ShouldReport(40),
            throttler.ShouldReport(49), throttler.ShouldReport(50), throttler.ShouldReport(51),
        };

        Assert.Equal([true, false, false, false, false, true], reported);
    }

    [Fact]
    public void AnIntermediateValueAfterHundred()
    {
        var (throttler, _) = Setup(0);
        throttler.ShouldReport(100);

        Assert.False(throttler.ShouldReport(50));
    }

    [Fact]
    public void ZeroAfterHundredStartsANewCycle()
    {
        var (throttler, _) = Setup(0);

        var reported = new[]
        {
            throttler.ShouldReport(0), throttler.ShouldReport(100), throttler.ShouldReport(0),
            throttler.ShouldReport(50), throttler.ShouldReport(100),
        };

        Assert.Equal([true, true, true, true, true], reported);
    }
}

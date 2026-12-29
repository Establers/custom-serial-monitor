using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class UiBatchLimitsTests
{
    private static readonly UiBatchLimits Logs = new(40, 400, 80);

    [Theory]
    [InlineData(100)]
    [InlineData(159)]
    [InlineData(160)]
    [InlineData(161)]
    [InlineData(500)]
    public void BurstSpansTwoEvenUpdatesWithoutLeavingATail(int count)
    {
        var first = Math.Min(count, Logs.ForPending(count, 0));
        var remaining = count - first;
        var second = Math.Min(remaining, Logs.ForPending(remaining, remaining));

        Assert.InRange(Math.Abs(first - second), 0, 1);
        Assert.Equal(count, first + second);
    }

    [Fact]
    public void SteadyInputDoesNotAlternateBetweenSmallAndLargeUpdates()
    {
        var pending = 0;
        for (var tick = 0; tick < 100; tick++)
        {
            var deferred = pending;
            pending += 100;
            var drained = Math.Min(pending, Logs.ForPending(pending, deferred));
            if (tick >= 10) Assert.InRange(drained, 99, 101);
            pending -= drained;
            Assert.InRange(pending, 0, 100);
        }
        Assert.True(Logs.ForPending(pending, pending) >= pending);
    }

    [Fact]
    public void SmallUpdatesStayImmediateAndLargeBacklogsStayBounded()
    {
        Assert.True(Logs.ForPending(40, 0) >= 40);
        Assert.Equal(400, Logs.ForPending(10_000, 0));
        Assert.Equal(400, Logs.ForPending(9_600, 9_600));
        Assert.Equal(400, Logs.ForPending(int.MaxValue, 0));
    }

    [Fact]
    public void FixedRateQueuesDoNotCatchUpOnTheNextTickWithoutAThreshold()
    {
        var limits = new UiBatchLimits(250, 400, 0);
        Assert.Equal(250, limits.ForPending(5000, 0));
        Assert.Equal(250, limits.ForPending(4750, 4750));
    }
}

using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class UiBatchWakeupTests
{
    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void OnlyVisibleOrdinaryBatchesCanBypassTheTimer()
    {
        var limits = new UiBatchLimits(40, 400, 80);
        Assert.True(limits.CanWake(1, 0, false, false));
        Assert.True(limits.CanWake(40, 0, false, false));
        Assert.False(limits.CanWake(0, 0, false, false));
        Assert.False(limits.CanWake(41, 0, false, false));
        Assert.False(limits.CanWake(300, 0, false, false));
        Assert.False(limits.CanWake(1, 1, false, false));
        Assert.False(limits.CanWake(10, 0, true, false));
        Assert.False(limits.CanWake(10, 0, false, true));
    }

    [Fact]
    public void WakeupsCoalesceAndRespectTheLastTimerOrEarlyDrain()
    {
        var clock = new Clock();
        var pending = new Queue<Action>();
        var drains = 0;
        var wake = new UiBatchWakeup(TimeSpan.FromMilliseconds(10), clock,
            action => { pending.Enqueue(action); return true; }, () => true, () => drains++);
        for (int i = 0; i < 1000; i++) wake.Request();
        Assert.Single(pending);
        pending.Dequeue()();
        Assert.Equal(1, drains);
        clock.Now = 9;
        wake.Request();
        Assert.Empty(pending);
        clock.Now = 10;
        wake.Request();
        wake.Drained(); // A timer beat the pending callback.
        pending.Dequeue()();
        Assert.Equal(1, drains);
        clock.Now = 21;
        wake.Request();
        pending.Dequeue()();
        Assert.Equal(2, drains);
    }

    [Fact]
    public void StateIsCheckedBothBeforePostingAndWhenTheDispatcherRuns()
    {
        var clock = new Clock();
        var eligible = false;
        var drains = 0;
        var pending = new Queue<Action>();
        var wake = new UiBatchWakeup(TimeSpan.FromMilliseconds(10), clock,
            action => { pending.Enqueue(action); return true; }, () => eligible, () => drains++);
        wake.Request();
        Assert.Empty(pending);
        eligible = true;
        wake.Request();
        eligible = false;
        pending.Dequeue()();
        Assert.Equal(0, drains);
        eligible = true;
        clock.Now = 20;
        wake.Request();
        wake.Stop();
        pending.Dequeue()();
        wake.Request();
        Assert.Empty(pending);
        Assert.Equal(0, drains);
    }

    [Fact]
    public void RejectedOrFaultedDispatchCannotStopTheReceiverOrBuildUpRetries()
    {
        foreach (var throws in new[] { false, true })
        {
            int attempts = 0;
            var wake = new UiBatchWakeup(TimeSpan.FromMilliseconds(10), new Clock(),
                _ => { attempts++; return throws ? throw new ObjectDisposedException("queue") : false; },
                () => true, () => Assert.Fail("No callback should run"));
            for (var i = 0; i < 100; i++) wake.Request();
            Assert.Equal(1, attempts);
        }
    }
}

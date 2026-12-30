using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class UiResponsivenessTests
{
    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public long Now { get; set; }
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void ABlockedDispatchOffersOneLiveSampleAndClosesTheSameRequestOnRecovery()
    {
        var clock = new Clock();
        Action? reply = null;
        var samples = new List<UiStackRequest>();
        using var monitor = new UiResponsivenessMonitor(
            action => { reply = action; return true; }, clock, () => 20, () => TimeSpan.Zero, _ => { }, samples.Add);
        monitor.Pulse();
        clock.Now = 200;
        monitor.Pulse();
        Assert.Empty(samples);
        clock.Now = 300;
        monitor.Pulse();
        clock.Now = 1400;
        monitor.Pulse();
        var live = Assert.Single(samples);
        Assert.True(live.Waiting);
        Assert.Equal(Environment.CurrentManagedThreadId, live.ThreadId);
        reply!();
        Assert.Equal(live with { Waiting = false }, samples[1]);
        Assert.Equal(2, samples.Count);
        clock.Now += 2000;
        monitor.Pulse();
        reply!();
        Assert.Equal(2, samples.Count);
    }

    [Fact]
    public void SlowCallbackReportsOnlyMethodNamesAndNeverFailsTheCaller()
    {
        var clock = new Clock();
        var reports = new List<string>();
        using (new UiWorkScope("quick", clock, reports.Add)) clock.Now += 1;
        Assert.Empty(reports);
        using (new UiWorkScope("layout", clock, reports.Add)) clock.Now += 250;
        var slow = Assert.Single(reports);
        Assert.Contains("layout", slow);
        Assert.Contains(nameof(SlowCallbackReportsOnlyMethodNamesAndNeverFailsTheCaller), slow);
        Assert.DoesNotContain(".cs:", slow);
        using (new UiWorkScope("error", clock, _ => throw new IOException())) clock.Now += 250;
    }

    [Fact]
    public void ShorterDelaysKeepTheCpuAndGcSamplesOfTheWorstDispatch()
    {
        var clock = new Clock();
        Action? reply = null;
        var cpu = 98;
        var pause = TimeSpan.Zero;
        var reports = new List<UiDelay>();
        using var monitor = new UiResponsivenessMonitor(
            action => { reply = action; return true; }, clock, () => cpu, () => pause, reports.Add);
        using (monitor.Track(UiActivity.CreateTab))
        {
            monitor.Pulse();
            clock.Now = 1200;
            using (monitor.Track(UiActivity.LoadXaml)) monitor.Pulse();
        }
        pause = TimeSpan.FromMilliseconds(81);
        clock.Now = 4150;
        reply!();
        cpu = 42;
        clock.Now += 100;
        using (monitor.Track(UiActivity.SearchScroll)) monitor.Pulse();
        clock.Now += 475;
        reply!();

        var diagnostic = reports[^1].ToString();
        Assert.Contains("dispatch=475ms", diagnostic);
        Assert.Contains("systemCpu=42%", diagnostic);
        Assert.Contains("dispatch=4150ms", diagnostic);
        Assert.Contains("systemCpu=98%", diagnostic);
        Assert.Contains("gc=81ms", diagnostic);
        Assert.Equal(UiActivity.SearchScroll, reports[^1].Sampled);
        Assert.Contains("sampled=CreateTab, LoadXaml", diagnostic);
        Assert.DoesNotContain("dispatch=1200ms", diagnostic);
        Assert.Equal(2, diagnostic.Split(Environment.NewLine).Length);
    }

    [Fact]
    public void ALongPendingDispatchImmediatelyLimitsBackgroundUiWorkUntilItReallyRecovers()
    {
        var clock = new Clock();
        var callbacks = new Queue<Action>();
        using var monitor = new UiResponsivenessMonitor(
            action => { callbacks.Enqueue(action); return true; }, clock, () => 2, () => TimeSpan.Zero, _ => { });
        monitor.Pulse();
        clock.Now = 1100;
        monitor.Pulse();
        Assert.True(monitor.UnderPressure);
        Assert.False(new UiBatchLimits(40, 400, 80).CanWake(1, 0, false, monitor.UnderPressure));
        callbacks.Dequeue()();
        Assert.True(monitor.UnderPressure);
        for (var i = 0; i < 20; i++)
        {
            clock.Now += 100;
            monitor.Pulse();
            callbacks.Dequeue()();
        }
        Assert.False(monitor.UnderPressure);
    }

    [Fact]
    public void OnlyTheFirstNormalReplyCanRecoverTheStalledGeneration()
    {
        var clock = new Clock();
        var callbacks = new Queue<Action>();
        var wakes = new List<long>();
        var reports = new List<UiDelay>();
        using var monitor = new UiResponsivenessMonitor(
            action => { callbacks.Enqueue(action); return true; }, clock, () => 2, () => TimeSpan.Zero, reports.Add,
            wake: wakes.Add);
        monitor.Pulse();
        var late = callbacks.Dequeue();
        clock.Now = 1900;
        monitor.Pulse();
        Assert.Empty(wakes);
        clock.Now = 2100;
        monitor.Pulse();
        var stamp = Assert.Single(wakes);
        Assert.False(monitor.DispatchStalled);
        Assert.False(monitor.RetryDispatch(stamp));
        Assert.False(monitor.WindowResponded(stamp + 1));
        Assert.True(monitor.WindowResponded(stamp));
        Assert.False(monitor.WindowResponded(stamp));
        Assert.True(monitor.RetryDispatch(stamp));
        Assert.False(monitor.RetryDispatch(stamp));
        clock.Now = 6000;
        for (var i = 0; i < 100; i++) monitor.Pulse();
        Assert.True(monitor.DispatchStalled);
        Assert.Single(wakes);
        Assert.Single(callbacks);
        callbacks.Dequeue()();
        Assert.False(monitor.DispatchStalled);
        Assert.False(reports[^1].Pending);

        monitor.Pulse();
        late();
        clock.Now += 6000;
        monitor.Pulse();
        Assert.True(monitor.DispatchStalled);
        Assert.Equal(2, wakes.Count);
        Assert.False(monitor.WindowResponded(stamp));
        monitor.Dispose();
        Assert.False(monitor.WindowResponded(wakes[^1]));
        Assert.False(monitor.DispatchStalled);
    }

    [Fact]
    public void ARecoveredProbeDoesNotWakeTheNextDispatch()
    {
        var clock = new Clock();
        Action? reply = null;
        var wakes = new List<long>();
        using var monitor = new UiResponsivenessMonitor(
            action => { reply = action; return true; }, clock, () => 4, () => TimeSpan.Zero, _ => { },
            wake: wakes.Add);
        monitor.Pulse();
        clock.Now = 3000;
        monitor.Pulse();
        var stamp = Assert.Single(wakes);
        Assert.True(monitor.WindowResponded(stamp));
        reply!();
        monitor.Pulse();
        Assert.False(monitor.RetryDispatch(stamp));
        Assert.False(monitor.DispatchStalled);
    }

    [Fact]
    public void AnUnresponsiveWindowHasOnlyOnePendingCallbackAndOneIncident()
    {
        var clock = new Clock();
        var pending = new Queue<Action>();
        var reports = new List<UiDelay>();
        var gc = TimeSpan.Zero;
        using var monitor = new UiResponsivenessMonitor(
            action => { pending.Enqueue(action); return true; }, clock, () => 16, () => gc, reports.Add);
        monitor.Pulse();
        for (int i = 1; i <= 1000; i++)
        {
            clock.Now = i * 100;
            monitor.Pulse();
        }
        Assert.Single(pending);
        Assert.Equal(new long[] { 1000, 5000, 30000, 60000 }, reports.Select(r => r.DispatchMs));
        Assert.All(reports, sample =>
        {
            Assert.True(sample.Pending);
            Assert.Equal(1, sample.StallCount);
            Assert.Equal(1, sample.LongDelayCount);
        });
        Assert.Equal(1, monitor.StallCount);
        Assert.Equal(1, monitor.LongDelayCount);
        gc = TimeSpan.FromMilliseconds(35);
        pending.Dequeue()();
        Assert.Equal(5, reports.Count);
        Assert.False(reports[^1].Pending);
        Assert.Equal(100000, reports[^1].DispatchMs);
        Assert.Equal(35, reports[^1].GcMs);
        Assert.Equal(1, monitor.StallCount);
        Assert.Equal(1, monitor.LongDelayCount);
        Assert.True(monitor.UnderPressure);
        monitor.Pulse();
        clock.Now += 250;
        pending.Dequeue()();
        Assert.Equal(2, monitor.StallCount);
        Assert.Equal(1, monitor.LongDelayCount);
    }

    [Fact]
    public void SkippedSamplesReportOneElapsedTimeAndRecoveryResetsTheSchedule()
    {
        var clock = new Clock { Now = 42 };
        var callbacks = new Queue<Action>();
        var samples = new List<UiDelay>();
        var requests = new List<UiStackRequest>();
        using var monitor = new UiResponsivenessMonitor(
            action => { callbacks.Enqueue(action); return true; }, clock, () => 2, () => TimeSpan.Zero,
            samples.Add, requests.Add);
        monitor.Pulse();
        clock.Now += 421000;
        for (var i = 0; i < 20; i++) monitor.Pulse();
        Assert.Equal(421000, Assert.Single(samples).DispatchMs);
        clock.Now += 59000;
        monitor.Pulse();
        Assert.Equal(480000, samples[^1].DispatchMs);
        Assert.True(Assert.Single(requests).Waiting);
        Assert.Single(callbacks);
        callbacks.Dequeue()();
        Assert.All(samples, sample => Assert.Contains("probe=42 ", sample.ToString()));
        Assert.False(samples[^1].Pending);
        Assert.False(requests[^1].Waiting);
        monitor.Pulse();
        clock.Now += 1000;
        monitor.Pulse();
        Assert.Equal(1000, samples[^1].DispatchMs);
        Assert.Equal(2, samples[^1].StallCount);
        Assert.Contains("probe=480042 ", samples[^1].ToString());
    }

    [Fact]
    public void SustainedCpuOrSlowUiEnablesCoalescingUntilTheWindowSettles()
    {
        var clock = new Clock();
        var cpu = 90;
        Action? pending = null;
        using var monitor = new UiResponsivenessMonitor(action => { pending = action; return true; },
            clock, () => cpu, () => TimeSpan.Zero, _ => { });
        void Step(int delay = 0)
        {
            clock.Now += 100;
            monitor.Pulse();
            clock.Now += delay;
            pending!();
        }
        Step();
        Assert.False(monitor.UnderPressure);
        Step();
        Step();
        Assert.True(monitor.UnderPressure);
        cpu = 40;
        Step();
        Assert.True(monitor.UnderPressure);
        for (int i = 0; i < 25; i++) Step();
        Assert.False(monitor.UnderPressure);
        Step(130);
        Assert.True(monitor.UnderPressure);
        Assert.Equal(0, monitor.StallCount);
    }

    [Fact]
    public void RecoveryToleratesBriefCpuSpikesButRequiresResponsiveDispatchAndLowAverageLoad()
    {
        var clock = new Clock();
        var cpu = 0;
        Action? pending = null;
        using var monitor = new UiResponsivenessMonitor(action => { pending = action; return true; },
            clock, () => cpu, () => TimeSpan.Zero, _ => { });
        void Step(int load, int delay = 0)
        {
            cpu = load;
            clock.Now += 100;
            monitor.Pulse();
            clock.Now += delay;
            pending!();
        }

        Step(45, 130);
        Assert.True(monitor.UnderPressure);
        for (var i = 0; i < 40; i++) Step(i % 2 == 0 ? 82 : 72);
        Assert.True(monitor.UnderPressure);
        Step(50, 25);
        for (var i = 0; i < 19; i++) Step(i % 4 == 0 ? 90 : 60);
        Assert.True(monitor.UnderPressure);
        Step(60);
        Assert.False(monitor.UnderPressure);
        for (var i = 0; i < 3; i++) Step(90);
        Assert.True(monitor.UnderPressure);
    }

    [Fact]
    public void DelayedSamplingReportsTheGapAndGcWithoutBlamingTheUiQueue()
    {
        var clock = new Clock();
        var gc = TimeSpan.Zero;
        var reports = new List<UiDelay>();
        using var monitor = new UiResponsivenessMonitor(action => { action(); return true; },
            clock, () => -1, () => gc, reports.Add);
        monitor.Pulse();
        clock.Now = 1600;
        gc = TimeSpan.FromMilliseconds(1200);
        monitor.Pulse();
        var gap = Assert.Single(reports);
        Assert.Equal(1500, gap.ProbeGapMs);
        Assert.Equal(1200, gap.GcMs);
        Assert.Equal(0, gap.DispatchMs);
        Assert.Equal(0, monitor.StallCount);
        Assert.Equal(0, monitor.LongDelayCount);
        Assert.False(monitor.UnderPressure);
        Assert.DoesNotContain("recovered", gap.ToString());
    }

    [Fact]
    public void RejectedDispatcherDuringShutdownDoesNotKeepSampling()
    {
        var attempts = 0;
        using var monitor = new UiResponsivenessMonitor(_ => { attempts++; return false; },
            new Clock(), () => 0, () => TimeSpan.Zero, _ => { });
        monitor.Pulse();
        monitor.Pulse();
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void LateTimerAndQueuedCallbacksAfterShutdownDoNothing()
    {
        var clock = new Clock();
        var queue = new Queue<Action>();
        var reports = new List<UiDelay>();
        using var monitor = new UiResponsivenessMonitor(action => { queue.Enqueue(action); return true; },
            clock, () => -1, () => TimeSpan.Zero, reports.Add);
        monitor.Pulse();
        monitor.Dispose();
        clock.Now = 5000;
        monitor.Pulse();
        queue.Dequeue()();
        Assert.Empty(reports);
        Assert.Empty(queue);
    }

    [Fact]
    public void BusyUiCoalescesShortBurstsButNeverThrottlesABacklog()
    {
        var limits = new UiBatchLimits(40, 400, 80);
        Assert.True(limits.Coalesce(100, 0, true));
        Assert.False(limits.Coalesce(100, 0, false));
        Assert.False(limits.Coalesce(100, 1, true));
        Assert.False(limits.Coalesce(400, 0, true));
        Assert.False(limits.Coalesce(9000, 8000, true));
        var clock = new Clock();
        var queue = new MemoryBoundedQueue<int>(10, 0, _ => 0);
        for (var i = 0; i < 8; i++) queue.Enqueue(i);
        var slice = new UiBatchSlice<int>(queue, TimeSpan.FromMilliseconds(3), 100, _ => 1, clock);
        var read = new List<int>();
        foreach (var item in slice.Read(8, underPressure: true)) { read.Add(item); clock.Now++; }
        Assert.Equal([0, 1], read);
        foreach (var item in slice.Read(8)) { read.Add(item); clock.Now++; }
        Assert.Equal([0, 1, 2, 3, 4], read);
        Assert.Equal(new[] { 5, 6, 7 }, slice.Read(8));
    }
}

using System.Reflection;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialBridgeLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StatisticsResetKeepsLiveQueueDurationAndHealthCounters()
    {
        await using var bridge = new SerialBridgeService();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_startedAt", System.Diagnostics.Stopwatch.GetTimestamp() - 60 * System.Diagnostics.Stopwatch.Frequency);
        Set(bridge, "_deviceToVirtualByteCount", 2048L);
        Set(bridge, "_droppedVirtualToDeviceByteCount", 33L);
        var queue = (BoundedByteQueue<byte[]>)Get(bridge, "_virtualToDeviceQueue")!;
        Assert.True(queue.TryEnqueue([1, 2], 2));
        Assert.True(queue.TryEnqueue([3], 1));
        Assert.True(queue.TryDequeue(out _));
        var meter = new BridgeStatisticsMeter();
        for (int i = 0; i < 7; i++) meter.RecordError($"error {i}");
        var before = meter.Sample(bridge, 7);
        Assert.StartsWith("3 B /", before.ToDevice.Peak);
        Assert.Equal("33 B", before.ToDevice.Lost);
        Assert.Equal(5, before.RecentErrors.Split(Environment.NewLine).Length);
        Assert.DoesNotContain("error 1", before.RecentErrors);

        var reset = meter.Sample(bridge, 7, reset: true);
        Assert.True(bridge.IsRunning);
        Assert.True(bridge.ConnectionDuration >= TimeSpan.FromMinutes(1));
        Assert.Equal("0 B/s", reset.ToVirtual.Rate);
        Assert.Equal("0 B", reset.ToVirtual.Total);
        Assert.Equal("0 B", reset.ToDevice.Lost);
        Assert.Equal(33, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal("1 B", reset.ToDevice.Pending);
        Assert.StartsWith("1 B /", reset.ToDevice.Peak);
        Assert.Empty(reset.RecentErrors);
        Assert.Equal("0", reset.Errors);
        Assert.True(queue.TryDequeue(out var remaining));
        Assert.Equal(new byte[] { 3 }, remaining);
        Set(bridge, "_deviceToVirtualByteCount", 2057L);
        Assert.Equal("9 B", meter.Sample(bridge, 7).ToVirtual.Total);
        await bridge.StopAsync(TestContext.Current.CancellationToken);
        var stopped = bridge.ConnectionDuration;
        Assert.Equal(stopped, bridge.ConnectionDuration);
        Assert.Equal("0 B/s", meter.Sample(bridge, 7).ToVirtual.Rate);
    }

    [Fact]
    public void RateUsesActualSampleIntervalAndIdleRateReturnsToZero()
    {
        var totals = new BridgeTotals(1500, 1, 0, 0);
        Assert.Equal("500 B/s", BridgeDirectionStatistics.Create(totals, default, 500, 2, default).Rate);
        Assert.Equal("0 B/s", BridgeDirectionStatistics.Create(totals, default, 1500, 1, default).Rate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedPortCleanupReturnsATaskAndRemainsTrackedAfterWaitCancellation(bool faultFirst)
    {
        await using var bridge = new SerialBridgeService();
        var port = new DelayedDisposePort();
        var cancellation = new CancellationTokenSource();
        Set(bridge, "_virtualPort", port);
        Set(bridge, "_cancellation", cancellation);
        Set(bridge, "_isRunning", true);
        using var stop = new CancellationTokenSource();
        var callerThread = 0;
        // A dedicated calling thread lets the test detect StopAsync blocking
        // before it even returns a Task, without hanging the test runner.
        var invocation = Task.Factory.StartNew(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            if (faultFirst) Invoke(bridge, "FaultBridge", "Injected bridge fault");
            return bridge.StopAsync(stop.Token);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await port.Entered.Task.WaitAsync(Deadline);
            var stopping = await invocation.WaitAsync(Deadline);
            Assert.NotEqual(callerThread, port.DisposeThread);
            Assert.False(stopping.IsCompleted);
            Assert.False(bridge.IsRunning);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(Deadline));

            var shutdown = Get(bridge, "_shutdownTask");
            Assert.NotNull(shutdown);
            Assert.Same(port, Get(bridge, "_virtualPort"));
            Assert.Same(cancellation, Get(bridge, "_cancellation"));
            Assert.True(cancellation.IsCancellationRequested);
            _ = cancellation.Token; // Still owned by the cleanup, not disposed by its canceled waiter.

            using var secondStop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                bridge.StopAsync(secondStop.Token).WaitAsync(Deadline));
            Assert.Same(shutdown, Get(bridge, "_shutdownTask"));
            await AssertRestartWaitsForCleanupAsync(bridge);
        }
        finally
        {
            port.Release.Set();
            await Record.ExceptionAsync(() => invocation.Unwrap().WaitAsync(Deadline));
            await bridge.StopAsync(default).WaitAsync(Deadline);
        }

        Assert.Equal(1, port.DisposeCalls);
        Assert.Null(Get(bridge, "_shutdownTask"));
        Assert.Null(Get(bridge, "_virtualPort"));
        Assert.Throws<ObjectDisposedException>(() => { _ = cancellation.Token; });
    }

    [Fact]
    public async Task CanceledStopKeepsTheOldSchedulerUntilItExitsAndTheNextManualTxCanSend()
    {
        await using var bridge = new SerialBridgeService();
        var cancellation = StartScheduler(bridge);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = bridge.QueueManualTransmitAsync(async _ =>
        {
            entered.SetResult();
            await release.Task; // Simulate a write that is slow to observe cancellation.
        }, default);
        var scheduler = (Task)Get(bridge, "_deviceWriterTask")!;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.StopAsync(stop.Token).WaitAsync(Deadline));
            Assert.Equal(ManualTransmitResult.Canceled, await manual.WaitAsync(Deadline));
            Assert.Same(scheduler, Get(bridge, "_deviceWriterTask"));
            Assert.Same(cancellation, Get(bridge, "_cancellation"));
            Assert.False(scheduler.IsCompleted);
            await AssertRestartWaitsForCleanupAsync(bridge);
        }
        finally
        {
            release.TrySetResult();
            await bridge.StopAsync(default).WaitAsync(Deadline);
        }

        // Start the next isolated run after the barrier, with no physical COM port.
        StartScheduler(bridge);
        var sends = 0;
        var next = bridge.QueueManualTransmitAsync(_ =>
        {
            Interlocked.Increment(ref sends);
            return Task.CompletedTask;
        }, default);
        Assert.Equal(ManualTransmitResult.Sent, await next.WaitAsync(Deadline));
        Assert.Equal(1, sends);
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateManualCompletionCannotOverwriteAnotherRequestOrRunsState(bool replaceRun)
    {
        await using var bridge = new SerialBridgeService();
        using var oldCancellation = StartScheduler(bridge);
        var scheduler = (Task)Get(bridge, "_deviceWriterTask")!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = bridge.QueueManualTransmitAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
        }, default);
        using var currentCancellation = new CancellationTokenSource();
        using var nextCancellation = new CancellationTokenSource();
        try
        {
            await entered.Task.WaitAsync(Deadline);
            oldCancellation.Cancel();
            Set(bridge, "_pendingManual", null);
            Set(bridge, "_manualTxState", ManualTxState.Idle);
            if (replaceRun) Set(bridge, "_cancellation", currentCancellation);
            var next = bridge.QueueManualTransmitAsync(_ => Task.CompletedTask, nextCancellation.Token);
            var pending = Get(bridge, "_pendingManual");
            Assert.Equal(ManualTxState.WaitingForBridgeIdle, bridge.ManualTxState);
            if (replaceRun) Set(bridge, "_virtualToDeviceWriteActive", true);

            release.TrySetResult();
            await scheduler.WaitAsync(Deadline);
            await old.WaitAsync(Deadline);
            Assert.Same(pending, Get(bridge, "_pendingManual"));
            Assert.Equal(ManualTxState.WaitingForBridgeIdle, bridge.ManualTxState);
            if (replaceRun) Assert.Equal(true, Get(bridge, "_virtualToDeviceWriteActive"));
            Assert.False(next.IsCompleted);
            nextCancellation.Cancel();
            Assert.Equal(ManualTransmitResult.Canceled, await next.WaitAsync(Deadline));
        }
        finally
        {
            release.TrySetResult();
            await scheduler.WaitAsync(Deadline);
            await bridge.StopAsync(default).WaitAsync(Deadline);
        }
    }

    private static async Task AssertRestartWaitsForCleanupAsync(SerialBridgeService bridge)
    {
        using var restart = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        // Reaching Open on this deliberately invalid name would fail instead of
        // honoring the caller's cancellation while waiting for the old cleanup.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.StartAsync(
            new BridgeSettings { VirtualPortName = "INVALID_TEST_PORT" }, new SerialSettings(),
            (_, _) => Task.CompletedTask, restart.Token).WaitAsync(Deadline));
        Assert.False(bridge.IsRunning);
    }

    private static CancellationTokenSource StartScheduler(SerialBridgeService bridge)
    {
        var cancellation = new CancellationTokenSource();
        Set(bridge, "_cancellation", cancellation);
        Set(bridge, "_isRunning", true);
        Set(bridge, "_manualTxIdleGuardMs", 0);
        var scheduler = (Task)Invoke(bridge, "RunDeviceSchedulerAsync",
            (Func<byte[], CancellationToken, Task>)((_, _) => Task.CompletedTask), cancellation.Token)!;
        Set(bridge, "_deviceWriterTask", scheduler);
        return cancellation;
    }

    private sealed class DelayedDisposePort : IBridgePort
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public int DisposeThread { get; private set; }
        public int DisposeCalls;

        public void Open() => throw new NotSupportedException();
        public void Close() { }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => throw new NotSupportedException();

        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCalls);
            DisposeThread = Environment.CurrentManagedThreadId;
            Entered.TrySetResult();
            Release.Wait();
        }
    }

    private static object? Get(object target, string name) => target.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType()
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
}

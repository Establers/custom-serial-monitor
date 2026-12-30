using System.Reflection;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialDriverTeardownTests
{
    [Fact]
    public async Task ExternalCancellationAndDisconnectJoinTheSameCallbacksWithoutBlockingEitherCaller()
    {
        var token = TestContext.Current.CancellationToken;
        using var lifetime = new CancellationTokenSource();
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), lifetime.Token);
        var old = Get(serial, "_currentReceiveSession")!;
        var sessionToken = (CancellationToken)old.GetType().GetProperty("CancellationToken")!.GetValue(old)!;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = sessionToken.Register(() =>
        {
            entered.TrySetResult();
            release.Wait(token);
        });
        var external = Task.Factory.StartNew(lifetime.Cancel, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            await external.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(serial.IsConnected);
            var invocation = Task.Factory.StartNew(() => serial.DisconnectAsync(token), token,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var disconnect = await invocation.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(disconnect.IsCompleted);
            using var retry = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                serial.ConnectAsync(new() { PortName = "MOCK" }, new(), retry.Token));
            Assert.Equal(0, Get(old, "_disposed"));
            release.Set();
            await disconnect.WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        finally { release.Set(); await external; }

        Assert.Equal(1, Get(old, "_disposed"));
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        Assert.True(serial.IsConnected);
    }

    [Fact]
    public async Task BlockedCancellationDoesNotBlockCallingThreadOrLetReopenOvertakeCleanup()
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        var old = Get(serial, "_currentReceiveSession")!;
        var sessionToken = (CancellationToken)old.GetType().GetProperty("CancellationToken")!.GetValue(old)!;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = sessionToken.Register(() =>
        {
            entered.SetResult();
            release.Wait(token);
        });
        using var stop = new CancellationTokenSource();
        var invocation = Task.Factory.StartNew(() => serial.DisconnectAsync(stop.Token), token,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            var disconnect = await invocation.WaitAsync(TimeSpan.FromSeconds(2), token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disconnect.WaitAsync(TimeSpan.FromSeconds(2), token));
            using var retry = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                serial.ConnectAsync(new() { PortName = "MOCK" }, new(), retry.Token));
            Assert.Equal(0, Get(old, "_disposed"));
        }
        finally
        {
            release.Set();
            await Record.ExceptionAsync(() => invocation.Unwrap());
        }
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        Assert.True(serial.IsConnected);
    }

    [Fact]
    public async Task FaultingCancellationCallbackCannotSkipDisconnectOrLeakTheOldSession()
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        var old = Get(serial, "_currentReceiveSession")!;
        var sessionToken = (CancellationToken)old.GetType().GetProperty("CancellationToken")!.GetValue(old)!;
        using var registration = sessionToken.Register(() => throw new IOException("Device cleanup failed."));
        var reader = serial.ReceivedBytes;
        var errors = new List<string>();
        serial.Error += (_, message) => errors.Add(message);

        await serial.DisconnectAsync(token).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(SerialConnectionState.Disconnected, serial.ConnectionState);
        Assert.Equal(1, Get(old, "_disposed"));
        Assert.Contains(errors, message => message.Contains("Device cleanup failed.", StringComparison.Ordinal));
        while (reader.TryRead(out var chunk)) chunk.Dispose();
        await reader.Completion.WaitAsync(TimeSpan.FromSeconds(3), token);
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        Assert.True(serial.IsConnected);
    }

    [Fact]
    public async Task LifetimeCancellationRetiresTheSessionWithoutRequiringAnExplicitDisconnect()
    {
        await using var serial = new SerialService();
        using var lifetime = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), lifetime.Token);
        var previous = Get(serial, "_currentReceiveSession")!;
        serial.StatusChanged += (_, _) =>
        {
            if (serial.ConnectionState == SerialConnectionState.Disconnected) stopped.TrySetResult();
        };
        lifetime.Cancel();
        Assert.False(serial.IsConnected);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Null(Get(serial, "_currentReceiveSession"));
        Assert.Equal(1, Get(previous, "_disposed"));
        Assert.Equal(0, serial.AppliedBaudRate);
        Assert.Equal(0, serial.ConnectionErrorCount);
    }

    [Fact]
    public async Task CancellationFromTheConnectedNotificationCannotLeaveAnInactiveSessionConnected()
    {
        await using var serial = new SerialService();
        using var lifetime = new CancellationTokenSource();
        serial.StatusChanged += (_, _) => { if (serial.IsConnected) lifetime.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            serial.ConnectAsync(new() { PortName = "MOCK" }, new(), lifetime.Token));
        Assert.Equal(SerialConnectionState.Disconnected, serial.ConnectionState);
        Assert.Null(Get(serial, "_currentReceiveSession"));
    }

    [Fact]
    public async Task DelayedCancellationCleanupCannotRetireAReplacementThatWonTheLifecycleGate()
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        using var lifetime = new CancellationTokenSource();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), lifetime.Token);
        var previous = serial.ReceiveSessionGeneration;
        var gate = (SemaphoreSlim)Get(serial, "_lifecycleGate")!;
        await gate.WaitAsync(token);
        Task reopen;
        try
        {
            reopen = serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
            lifetime.Cancel();
            Assert.False(serial.IsConnected);
        }
        finally { gate.Release(); }
        await reopen.WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.True(serial.ReceiveSessionGeneration > previous);
        await serial.SendBytesAsync([1], "OK", token);
        Assert.Equal(1, serial.WrittenByteCount);
        Assert.True(serial.IsConnected);
    }

    [Fact]
    public async Task RetiredSessionCannotDisconnectAReopenWhilePublishingItsLastState()
    {
        await using var serial = new SerialService();
        var sessionType = typeof(SerialService).GetNestedType("ReceiveSession", BindingFlags.NonPublic)!;
        var old = Activator.CreateInstance(sessionType, 1L, true, CancellationToken.None)!;
        Set(serial, "_receiveGeneration", 1L);
        Set(serial, "_pendingReceiveTeardown", Task.CompletedTask);
        var finish = typeof(SerialService).GetMethod("FinishTimedOutReceiveTeardownAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var returned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retiring = new Thread(() =>
        {
            try { returned.SetResult((Task)finish.Invoke(serial, [old, Task.CompletedTask])!); }
            catch (Exception ex) { returned.SetException(ex); }
        }) { IsBackground = true };

        Task reopen;
        lock (Get(serial, "_stateGate")!)
        {
            retiring.Start();
            // Stop the old callback just before its state write. The gate is
            // reentrant, so MOCK can open a new session on this thread first.
            Assert.True(SpinWait.SpinUntil(() => Get(serial, "_pendingReceiveTeardown") is null &&
                (retiring.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(3)));
            reopen = serial.ConnectAsync(new() { PortName = "MOCK" }, new(), TestContext.Current.CancellationToken);
            Assert.True(serial.IsConnected);
        }
        await reopen;
        await returned.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(2, serial.ReceiveSessionGeneration);
        Assert.True(serial.IsConnected);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FailedOpenCleanupDoesNotExtendCancellationOrAnExpiredOpenDeadline(bool opening, bool cancel)
    {
        await using var serial = new SerialService();
        using var stop = new CancellationTokenSource();
        var sessionType = typeof(SerialService).GetNestedType("ReceiveSession", BindingFlags.NonPublic)!;
        var session = Activator.CreateInstance(sessionType, 1L, false, CancellationToken.None)!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = opening ? release.Task : Task.CompletedTask;
        if (!opening) Set(session, "_portRetirementTask", release.Task);
        if (cancel) stop.CancelAfter(TimeSpan.FromMilliseconds(100));
        var cleanupMethod = typeof(SerialService).GetMethod("CleanupFailedReceiveSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cleanup = (Task)cleanupMethod.Invoke(serial, [session, null, opened, stop.Token])!;
        try
        {
            await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(Get(serial, "_pendingReceiveTeardown"));
            Assert.Equal(0, Get(session, "_disposed"));
            using var reconnect = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                serial.ConnectAsync(new() { PortName = "MOCK" }, new(), reconnect.Token));
            Assert.Equal(0, serial.ReceiveSessionGeneration);
        }
        finally { release.TrySetResult(); await cleanup; }
        await serial.DisconnectAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        using var finished = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while ((int)Get(session, "_disposed")! == 0) await Task.Delay(10, finished.Token);
    }

    [Fact]
    public async Task DisconnectCancellationInterruptsAnAlreadyPendingDriverRetirement()
    {
        await using var serial = new SerialService();
        using var stop = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(serial, "_pendingReceiveTeardown", release.Task);
        var disconnect = serial.DisconnectAsync(stop.Token);
        try
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disconnect.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Same(release.Task, Get(serial, "_pendingReceiveTeardown"));
        }
        finally { release.TrySetResult(); await Record.ExceptionAsync(() => disconnect); }
        await serial.DisconnectAsync(default);
        Assert.Equal(SerialConnectionState.Disconnected, serial.ConnectionState);
    }

    [Fact]
    public async Task DisconnectCancellationRetainsResourcesUntilTheDelayedDriverCloseActuallyEnds()
    {
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), default);
        var generation = serial.ReceiveSessionGeneration;
        var session = Get(serial, "_currentReceiveSession")!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Hold precisely the same retirement task used by native Close()/Dispose().
        Set(session, "_portRetirementTask", release.Task);
        using var stop = new CancellationTokenSource();
        var disconnect = serial.DisconnectAsync(stop.Token);
        try
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disconnect.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.NotNull(Get(serial, "_pendingReceiveTeardown"));
            Assert.False(serial.IsConnected);
            using var reconnectStop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                serial.ConnectAsync(new() { PortName = "MOCK" }, new(), reconnectStop.Token));
            Assert.Equal(generation, serial.ReceiveSessionGeneration);
        }
        finally { release.TrySetResult(); await Record.ExceptionAsync(() => disconnect); }
        await serial.DisconnectAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), default);
        Assert.True(serial.ReceiveSessionGeneration > generation);
        Assert.True(serial.IsConnected);
    }

    private static object? Get(object target, string field) => target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string field, object value) => target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}

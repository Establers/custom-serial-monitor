using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class BridgeDriverTimeoutTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PortTimeout = TimeSpan.FromMilliseconds(250);

    private static Task StartAsync(SerialBridgeService bridge, CancellationToken token) =>
        bridge.StartAsync(new() { VirtualPortName = "test" }, new(), (_, _) => Task.CompletedTask, token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledOpenReleasesCallerButRetiresPortBeforeAllowingRestart(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = new ControlledPort();
        first.AllowOpen.Reset();
        var next = new ControlledPort();
        var created = 0;
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(),
            createPort: (_, _) => ++created == 1 ? first : next, portTimeout: PortTimeout);
        var opening = StartAsync(bridge, lifetime.Token);
        try
        {
            await first.Opening.Task.WaitAsync(Deadline, token);
            if (cancel) lifetime.Cancel();
            var failure = await Record.ExceptionAsync(() => opening).AsTask().WaitAsync(Deadline, token);
            if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else Assert.IsType<TimeoutException>(failure);
            Assert.False(bridge.IsRunning);
            Assert.False(first.Closing.Task.IsCompleted);
            await Assert.ThrowsAsync<TimeoutException>(() => StartAsync(bridge, token)).WaitAsync(Deadline, token);
            Assert.Equal(1, created);
            Assert.False(first.Closing.Task.IsCompleted);
        }
        finally
        {
            first.AllowOpen.Set();
            await Record.ExceptionAsync(() => opening).AsTask().WaitAsync(Deadline, token);
        }

        await first.Disposed.Task.WaitAsync(Deadline, token);
        Assert.Equal(0, first.Reads);
        await StartAsync(bridge, token);
        Assert.True(bridge.IsRunning);
        await bridge.StopAsync(token);
        Assert.Equal(1, first.Closes);
        Assert.Equal(1, next.Closes);
    }

    [Fact]
    public async Task StalledCloseIsReportedAndDisposalLeavesOneCleanupInCharge()
    {
        var token = TestContext.Current.CancellationToken;
        var port = new ControlledPort();
        port.AllowClose.Reset();
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(),
            createPort: (_, _) => port, portTimeout: PortTimeout);
        var errors = new List<string>();
        bridge.Error += (_, message) => errors.Add(message);
        await StartAsync(bridge, token);
        try
        {
            var stopping = bridge.StopAsync(CancellationToken.None);
            await port.Closing.Task.WaitAsync(Deadline, token);
            await Assert.ThrowsAsync<TimeoutException>(() => stopping).WaitAsync(Deadline, token);
            Assert.False(bridge.IsRunning);
            Assert.NotEmpty(errors);
            Assert.NotNull(bridge.LastError);
            await bridge.DisposeAsync().AsTask().WaitAsync(Deadline, token);
            Assert.False(port.Disposed.Task.IsCompleted);
        }
        finally { port.AllowClose.Set(); }

        await port.Disposed.Task.WaitAsync(Deadline, token);
        Assert.Equal(1, port.Closes);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => StartAsync(bridge, token));
    }

    private sealed class ControlledPort : IBridgePort
    {
        internal readonly ManualResetEventSlim AllowOpen = new(true), AllowClose = new(true);
        internal readonly TaskCompletionSource Opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads, Closes;

        public void Open()
        {
            Opening.TrySetResult();
            AllowOpen.Wait();
        }

        public void Close()
        {
            Interlocked.Increment(ref Closes);
            Closing.TrySetResult();
            AllowClose.Wait();
        }

        public void Dispose() => Disposed.TrySetResult();
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
    }
}

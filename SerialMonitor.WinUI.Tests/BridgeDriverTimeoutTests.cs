using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class BridgeDriverTimeoutTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PortTimeout = TimeSpan.FromMilliseconds(250);

    private static Task StartAsync(SerialBridgeService bridge, CancellationToken token) =>
        bridge.StartAsync(new() { VirtualPortName = "test" }, new(), (_, _) => Task.CompletedTask, token);

    [Fact]
    public async Task ExhaustedStopBudgetCannotLetAnInProgressOpenPublishALiveBridge()
    {
        var token = TestContext.Current.CancellationToken;
        var port = new ControlledPort();
        port.AllowOpen.Reset();
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(),
            createPort: (_, _) => port, portTimeout: PortTimeout);
        var opening = StartAsync(bridge, token);
        try
        {
            await port.Opening.Task.WaitAsync(Deadline, token);
            // The caller already spent its budget waiting behind the UI gate.
            var requested = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
            await Assert.ThrowsAsync<TimeoutException>(() => bridge.StopWithinAsync(requested, token));
            Assert.False(port.Closing.Task.IsCompleted);
        }
        finally { port.AllowOpen.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening).WaitAsync(Deadline, token);
        await port.Disposed.Task.WaitAsync(Deadline, token);
        Assert.False(bridge.IsRunning);
        Assert.Equal(0, port.Reads);
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public async Task EnteredLogCallbackCannotResolveAReplacementParserQueue()
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        var settings = new SerialSettings { PortName = "MOCK" };
        await serial.ConnectAsync(settings, new(), token);
        var first = serial.BindBridgeLogInput();
        await serial.DisconnectAsync(token);
        await serial.ConnectAsync(settings, new(), token);
        await using var logs = new BridgeLogProcessor { OrderInput = first };
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        parser.AttachBridgeLogs(logs);
        await parser.StartAsync(serial.ReceivedBytes, settings, token);
        try
        {
            Assert.False(logs.TryEnqueue("stale\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            logs.OrderInput = serial.BindBridgeLogInput();
            Assert.True(logs.TryEnqueue("fresh\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            await serial.DisconnectAsync(token);
            await parser.DrainAsync(token);
            var input = new List<string>();
            await foreach (var line in parser.Logs.ReadAllAsync(token))
                if (line.IsExternalInput) input.Add(line.Text);
            Assert.Equal(["fresh"], input);
            Assert.Equal(1, logs.DroppedInputChunkCount);
        }
        finally { await parser.StopAsync(token); }
    }

    [Fact]
    public async Task StopWaitersShareCleanupAndOneTimeoutWindow()
    {
        var token = TestContext.Current.CancellationToken;
        var port = new ControlledPort();
        port.AllowClose.Reset();
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(),
            createPort: (_, _) => port, portTimeout: PortTimeout);
        await StartAsync(bridge, token);
        try
        {
            using var cancel = new CancellationTokenSource();
            var first = bridge.StopAsync(cancel.Token);
            await port.Closing.Task.WaitAsync(Deadline, token);
            var waiters = Enumerable.Range(0, 5).Select(_ => bridge.StopAsync(token)).ToArray();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await Task.WhenAll(waiters.Select(task => Assert.ThrowsAsync<TimeoutException>(() => task)))
                .WaitAsync(PortTimeout * 3, token);
            Assert.False(port.Disposed.Task.IsCompleted);
        }
        finally { port.AllowClose.Set(); }
        await bridge.StopAsync(token).WaitAsync(Deadline, token);
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public async Task ReadCompletingAfterStopTimeoutCannotReachReplacementSerialLog()
    {
        var token = TestContext.Current.CancellationToken;
        var port = new ControlledPort { LastRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var serial = new SerialService();
        await using var formatter = new BridgeLogProcessor { OrderInput = serial.TryQueueBridgeLog };
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        parser.AttachBridgeLogs(formatter);
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(),
            createPort: (_, _) => port, portTimeout: PortTimeout);
        bridge.ObserveExternalInput = (data, at) => formatter.TryObserve(data, RxDisplayMode.Terminal, RxEncodingMode.Utf8, at);
        var settings = new SerialSettings { PortName = "MOCK" };
        try
        {
            await serial.ConnectAsync(settings, new(), token);
            await parser.StartAsync(serial.ReceivedBytes, settings, token);
            await StartAsync(bridge, token);
            await port.Reading.Task.WaitAsync(Deadline, token);
            await Assert.ThrowsAsync<TimeoutException>(() => bridge.StopAsync(token)).WaitAsync(Deadline, token);
            await serial.DisconnectAsync(token);
            await parser.DrainAsync(token);
            await serial.ConnectAsync(settings, new(), token);
            await parser.StartAsync(serial.ReceivedBytes, settings, token);
            port.LastRead.SetResult();
            await bridge.StopAsync(token).WaitAsync(Deadline, token);
            await serial.DisconnectAsync(token);
            await parser.DrainAsync(token);
            await foreach (var line in parser.Logs.ReadAllAsync(token)) Assert.False(line.IsExternalInput);
            Assert.Equal(11, bridge.DroppedVirtualToDeviceByteCount);
            Assert.Equal(1, bridge.DroppedVirtualToDeviceChunkCount);
            Assert.Equal(0, serial.WrittenByteCount);
        }
        finally
        {
            port.LastRead.TrySetResult();
            await parser.StopAsync(token);
        }
    }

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
        internal readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? LastRead;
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
            Reading.TrySetResult();
            if (LastRead is not null)
            {
                await LastRead.Task;
                "OLD-BRIDGE\n"u8.CopyTo(buffer.Span);
                return 11;
            }
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
    }
}

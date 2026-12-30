using System.Reflection;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialBridgeLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public void PreparingBridgeCodeCannotCallAWriterOrCreateALogEntry()
    {
        var calls = 0;
        Action<byte[], DateTimeOffset> observe = (_, _) => calls++;
        Func<byte[], CancellationToken, Task> submit = (_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        };
        BridgeCodePreparation.Prepare(submit, observe);
        BridgeCodePreparation.Prepare(submit, observe);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PreparingAWriterTwiceStartsOneWorkerAndSendsNothing()
    {
        var writes = new List<byte>();
        using var queue = new SerialWriteQueue((bytes, _) => writes.AddRange(bytes.Span));
        queue.PrepareWorker();
        var worker = Assert.IsAssignableFrom<Task>(Get(queue, "_worker"));
        queue.PrepareWorker();
        Assert.Same(worker, Get(queue, "_worker"));
        Assert.Equal(0, queue.PendingBytes);
        await queue.Enqueue(new byte[] { 0, 0x11, 0x13, 0xff }, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 0, 0x11, 0x13, 0xff }, writes);
    }

    [Fact]
    public async Task AManualWriteAlreadyInProgressOwnsTheSlotUntilCompletion()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new System.Collections.Concurrent.ConcurrentQueue<byte>();
        Func<byte[], CancellationToken, Task> submit = (bytes, _) =>
        {
            writes.Enqueue(bytes[0]);
            if (bytes[0] == 3) drained.TrySetResult();
            return Task.CompletedTask;
        };
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        Set(bridge, "_manualTxIdleGuardMs", 0);
        bridge.SubmitDeviceWrite = submit;
        Set(bridge, "_deviceWriterTask", Invoke(bridge, "RunDeviceSchedulerAsync", submit, life.Token));
        var manual = bridge.QueueManualTransmitAsync(async token =>
        {
            manualStarted.SetResult();
            await release.Task.WaitAsync(token);
            writes.Enqueue(0);
        }, timeout.Token);
        try
        {
            await manualStarted.Task.WaitAsync(timeout.Token);
            Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(3), life.Token));
            Assert.Equal(3, bridge.PendingVirtualToDeviceByteCount);
            Assert.Empty(writes);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(ManualTransmitResult.Sent, await manual.WaitAsync(timeout.Token));
        await drained.Task.WaitAsync(timeout.Token);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, writes);
    }

    [Fact]
    public async Task DeviceSamplesDoNotWakeAnIdleReverseScheduler()
    {
        await using var bridge = new SerialBridgeService();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", new CancellationTokenSource());
        for (var i = 0; i < 128; i++)
            Assert.True(bridge.TryEnqueueDeviceChunk(new([(byte)i], i, false, 0)));
        Assert.Equal(0, ((SemaphoreSlim)Get(bridge, "_arbiterSignal")!).CurrentCount);
    }

    [Fact]
    public async Task RawDeliveryStaysOnOneWorkerAcrossIdleAndPendingWrites()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var port = new RecordingPort();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        Set(bridge, "_writerTask", Invoke(bridge, "RunVirtualWriterAsync", port, life.Token));
        try
        {
            Assert.True(bridge.TryEnqueueDeviceChunk(new([1], 1, false, 0)));
            var first = await port.Writes.Reader.ReadAsync(timeout.Token);
            Assert.False(first.Thread.IsThreadPoolThread);
            Assert.Equal(1, first.Value);
            Assert.True(bridge.TryEnqueueDeviceChunk(new([2], 2, false, 0)));
            Assert.False(port.Writes.Reader.TryRead(out _));
            port.Release.SetResult();
            var second = await port.Writes.Reader.ReadAsync(timeout.Token);
            Assert.Same(first.Thread, second.Thread);
            Assert.Equal(2, second.Value);
        }
        finally { port.Release.TrySetResult(); }
        await bridge.StopAsync(timeout.Token);
        Assert.Equal(2, bridge.DeviceToVirtualByteCount);
        Assert.Equal(0, bridge.DroppedDeviceToVirtualByteCount);
    }

    private sealed class RecordingPort : IBridgePort
    {
        public readonly System.Threading.Channels.Channel<(Thread Thread, byte Value)> Writes =
            System.Threading.Channels.Channel.CreateBounded<(Thread, byte)>(2);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() { }
        public void Close() { }
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            Writes.Writer.TryWrite((Thread.CurrentThread, buffer.Span[0]));
            return new(Release.Task);
        }
    }

    [Fact]
    public async Task IdleLiveWriterReleasesTheLastDeviceBufferBeforeTheNextFrame()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var port = new RecordingPort();
        port.Release.SetResult();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        Set(bridge, "_writerTask", Invoke(bridge, "RunVirtualWriterAsync", port, life.Token));
        var payload = EnqueueDeviceFrame(bridge);
        await port.Writes.Reader.ReadAsync(timeout.Token);
        while (bridge.DeviceToVirtualChunkCount == 0) await Task.Delay(1, timeout.Token);
        Assert.Equal(0, bridge.PendingDeviceToVirtualByteCount);
        Assert.Equal(65536, bridge.DeviceToVirtualByteCount);
        for (int i = 0; i < 10 && payload.IsAlive; i++)
        {
            await Task.Delay(20, timeout.Token);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(payload.IsAlive);
        Assert.True(bridge.IsRunning);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference EnqueueDeviceFrame(SerialBridgeService bridge)
    {
        var bytes = new byte[65536];
        Assert.True(bridge.TryEnqueueDeviceChunk(new(bytes, 1, false, 0)));
        return new WeakReference(bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BridgeLifetimeStopsExternalFifoAndBacklogBeforeLinkedCallbacksRun(bool direct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        var token = timeout.Token;
        using var lifetime = new CancellationTokenSource();
        using var hold = new ManualResetEventSlim();
        using var gate = new SemaphoreSlim(0, 1);
        int writes = 0;
        using var queue = new SerialWriteQueue((_, _) => Interlocked.Increment(ref writes), gate);
        await using var bridge = new SerialBridgeService();
        var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int submissions = 0;
        async Task Send(byte[] bytes, CancellationToken bridgeToken)
        {
            Interlocked.Increment(ref submissions);
            // Model SerialService linking the bridge to an independent device session.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(bridgeToken, token);
            var pending = queue.Enqueue(bytes, linked.Token, new(bridgeToken, token, token));
            started.TrySetResult();
            try { await pending; }
            finally { settled.TrySetResult(); }
        }
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", run);
        Set(bridge, "_lifetimeToken", lifetime.Token);
        Func<byte[], CancellationToken, Task> submit = Send;
        if (direct) bridge.SubmitDeviceWrite = submit;
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(2), run.Token));
        if (!direct) Set(bridge, "_deviceWriterTask", Invoke(bridge, "RunDeviceSchedulerAsync", submit, run.Token));
        await started.Task.WaitAsync(token);
        Assert.Equal(1, bridge.PendingVirtualToDeviceByteCount);
        // The worker can see the original cancellation before reaching the
        // gate and cancel its own run. Observe callback propagation separately.
        using var witness = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var delay = lifetime.Token.Register(() => { blocked.SetResult(); hold.Wait(token); });
        var canceled = lifetime.CancelAsync();
        try
        {
            await blocked.Task.WaitAsync(token);
            Assert.True(lifetime.IsCancellationRequested);
            Assert.False(witness.IsCancellationRequested);
            gate.Release();
            await settled.Task.WaitAsync(token);
            Assert.Equal(0, Volatile.Read(ref writes));
            while (bridge.IsRunning) await Task.Delay(1, token);
        }
        finally { hold.Set(); }
        await canceled.WaitAsync(token);
        await bridge.StopAsync(token);
        Assert.Equal(1, submissions);
        Assert.Equal(0, bridge.VirtualToDeviceByteCount);
        Assert.Equal(2, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    [Fact]
    public async Task DeviceFrameWaitingForVirtualDriverChecksOriginalLifetime()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        var token = timeout.Token;
        using var lifetime = new CancellationTokenSource();
        using var hold = new ManualResetEventSlim();
        using var gate = new SemaphoreSlim(0, 1);
        int writes = 0;
        using var queue = new SerialWriteQueue((_, _) => Interlocked.Increment(ref writes), gate);
        await using var bridge = new SerialBridgeService();
        var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", run);
        Set(bridge, "_lifetimeToken", lifetime.Token);
        Set(bridge, "_writerTask", Invoke(bridge, "RunVirtualWriterAsync", new QueuedPort(queue), run.Token));
        Assert.True(bridge.TryEnqueueDeviceChunk(new([1, 2], 1, false, 0)));
        while (queue.PendingBytes == 0) await Task.Delay(1, token);
        using var witness = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var delay = lifetime.Token.Register(() => { blocked.SetResult(); hold.Wait(token); });
        var canceled = lifetime.CancelAsync();
        try
        {
            await blocked.Task.WaitAsync(token);
            Assert.False(witness.IsCancellationRequested);
            gate.Release();
            while (bridge.IsRunning && bridge.DeviceToVirtualByteCount == 0) await Task.Delay(1, token);
            Assert.Equal(0, Volatile.Read(ref writes));
        }
        finally { hold.Set(); }
        await canceled.WaitAsync(token);
        await bridge.StopAsync(token);
        Assert.Equal(0, bridge.DeviceToVirtualByteCount);
        Assert.Equal(2, bridge.DroppedDeviceToVirtualByteCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    private sealed class QueuedPort(SerialWriteQueue queue) : IBridgePort
    {
        public void Open() { }
        public void Close() { }
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => queue.Enqueue(buffer, token);
    }

    [Fact]
    public async Task ConfirmedExternalWriteSurvivesCancellationButItsBacklogDoesNotStart()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        var token = timeout.Token;
        using var lifetime = new CancellationTokenSource();
        using var hold = new ManualResetEventSlim();
        await using var bridge = new SerialBridgeService();
        var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<byte>();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", run);
        Set(bridge, "_lifetimeToken", lifetime.Token);
        bridge.SubmitDeviceWrite = (bytes, _) =>
        {
            writes.Add(bytes[0]);
            return confirmed.Task;
        };
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(2), run.Token));
        Assert.Equal(1, bridge.PendingVirtualToDeviceByteCount);
        using var delay = lifetime.Token.Register(() => { blocked.SetResult(); hold.Wait(token); });
        var canceled = lifetime.CancelAsync();
        try
        {
            await blocked.Task.WaitAsync(token);
            confirmed.SetResult();
            while (bridge.IsRunning && bridge.VirtualToDeviceByteCount < 2) await Task.Delay(1, token);
        }
        finally { hold.Set(); }
        await canceled.WaitAsync(token);
        await bridge.StopAsync(token);
        Assert.Equal(new byte[] { 1 }, writes);
        Assert.Equal(1, bridge.VirtualToDeviceByteCount);
        Assert.Equal(1, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    [Fact]
    public async Task ACompletedNativeWriteDrainsAlreadyObservedCommandsWithoutAnotherSchedulerWake()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new System.Collections.Concurrent.ConcurrentQueue<byte>();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        bridge.SubmitDeviceWrite = (bytes, _) =>
        {
            writes.Enqueue(bytes[0]);
            if (bytes[0] == 3) finished.TrySetResult();
            return bytes[0] == 1 ? first.Task : Task.CompletedTask;
        };
        // Leave the general scheduler parked. The reader must not block
        // behind #1 and the write completion must own the remaining FIFO.
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(3), life.Token));
        first.SetResult();
        await finished.Task.WaitAsync(timeout.Token);
        await bridge.StopAsync(timeout.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, writes);
        Assert.Equal(3, bridge.VirtualToDeviceByteCount);
        Assert.Equal(0, bridge.DroppedVirtualToDeviceByteCount);
    }

    [Fact]
    public async Task NativeBacklogStopsOnSynchronousRejectionAndDoesNotRetryAPartialCommand()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new List<byte>();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        bridge.Error += (_, _) => fault.TrySetResult();
        bridge.SubmitDeviceWrite = (bytes, _) =>
        {
            attempts.Add(bytes[0]);
            if (bytes[0] == 1) return first.Task;
            throw new SerialWriteInterruptedException(1, 4, true, new IOException("interrupted"));
        };
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(3, 4), life.Token));
        first.SetResult();
        await fault.Task.WaitAsync(timeout.Token);
        await bridge.StopAsync(timeout.Token);
        Assert.Equal(new byte[] { 1, 2 }, attempts);
        Assert.Equal(5, bridge.VirtualToDeviceByteCount);
        Assert.Equal(7, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(2, bridge.DroppedVirtualToDeviceChunkCount);
        Assert.Equal(1, bridge.ErrorCount);
    }

    [Fact]
    public async Task IdleReaderSubmitsBeforeAnotherReadAndBusyTrafficRemainsOrdered()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Deadline);
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var reader = new BurstPort(3);
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        Set(bridge, "_manualTxIdleGuardMs", 0);
        bridge.ObserveExternalInput = (payload, _) => events.Enqueue($"log {payload[0]}");
        Func<byte[], CancellationToken, Task> submit = (payload, _) =>
        {
            events.Enqueue($"tx {payload[0]}");
            return payload[0] == 1 ? gate.Task : Task.CompletedTask;
        };
        bridge.SubmitDeviceWrite = submit;
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", reader, life.Token));
        try
        {
            Assert.Equal(new[] { "log 1", "tx 1", "log 2", "log 3" }, events);
            Assert.Equal(2, bridge.PendingVirtualToDeviceByteCount);
            Set(bridge, "_deviceWriterTask", Invoke(bridge, "RunDeviceSchedulerAsync", submit, life.Token));
            var manual = bridge.QueueManualTransmitAsync(_ =>
            {
                events.Enqueue("manual");
                return Task.CompletedTask;
            }, timeout.Token);
            Assert.False(manual.IsCompleted);
            Assert.Equal(2, bridge.PendingVirtualToDeviceByteCount);
            gate.SetResult();
            Assert.Equal(ManualTransmitResult.Sent, await manual.WaitAsync(timeout.Token));
            Assert.Equal(new[] { "log 1", "tx 1", "log 2", "log 3", "tx 2", "tx 3", "manual" }, events);
            Assert.Equal(3, bridge.VirtualToDeviceByteCount);
            Assert.Equal(0, bridge.DroppedVirtualToDeviceByteCount);
        }
        finally { gate.TrySetResult(); }
    }

    [Fact]
    public async Task StoppingWaitsForDirectWriteAndAccountsForItsPartialResultOnlyOnce()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", life);
        Func<byte[], CancellationToken, Task> submit = (_, _) => gate.Task;
        bridge.SubmitDeviceWrite = submit;
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", new BurstPort(3, 4), life.Token));
        var stopping = bridge.StopAsync(token);
        try
        {
            Assert.Equal(8, bridge.PendingVirtualToDeviceByteCount);
            Assert.False(stopping.IsCompleted);
        }
        finally { gate.TrySetException(new SerialWriteInterruptedException(2, 4, false, new OperationCanceledException())); }
        await stopping.WaitAsync(Deadline, token);
        await bridge.StopAsync(token);
        Assert.Equal(2, bridge.VirtualToDeviceByteCount);
        Assert.Equal(10, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(3, bridge.DroppedVirtualToDeviceChunkCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    private sealed class BurstPort(int count, int size = 1) : IBridgePort
    {
        private int _reads;
        public void Open() { }
        public void Close() { }
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (_reads == count) return new(WaitForStopAsync(token));
            buffer.Span[..size].Fill((byte)++_reads);
            return new(size);
        }
        private static async Task<int> WaitForStopAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task StopCancelsDriverWaitEvenWhenLifetimeCallbacksAreStalled()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Deadline);
        var token = limit.Token;
        await using var bridge = new SerialBridgeService();
        var lifetime = StartScheduler(bridge);
        using var gate = new SemaphoreSlim(0, 1);
        using var release = new ManualResetEventSlim();
        int writes = 0;
        using var queue = new SerialWriteQueue((_, _) => Interlocked.Increment(ref writes), gate);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = bridge.QueueManualTransmitAsync(ct =>
        {
            var send = queue.Enqueue(new byte[] { 0x45 }, ct);
            queued.SetResult();
            return send.AsTask();
        }, token);
        await queued.Task.WaitAsync(token);
        using var delay = lifetime.Token.Register(() =>
        {
            blocked.TrySetResult();
            release.Wait(token);
        });
        var stopping = bridge.StopAsync(token);
        try
        {
            await blocked.Task.WaitAsync(token);
            Assert.Equal(ManualTransmitResult.Canceled, await manual.WaitAsync(token));
            Assert.Equal(0, queue.PendingBytes);
            gate.Release();
        }
        finally { release.Set(); }
        await stopping.WaitAsync(token);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ReadFinishingDuringPortCloseIsCountedOnceWithoutAnOverflow()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new SerialBridgeService();
        var lifetime = new CancellationTokenSource();
        var port = new LastReadPort();
        Set(bridge, "_isRunning", true);
        Set(bridge, "_cancellation", lifetime);
        Set(bridge, "_virtualPort", port);
        Set(bridge, "_readerTask", Invoke(bridge, "RunVirtualReaderAsync", port, lifetime.Token));
        await bridge.StopAsync(token).WaitAsync(Deadline, token);
        await bridge.StopAsync(token);
        Assert.Equal(3, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(1, bridge.DroppedVirtualToDeviceChunkCount);
        Assert.Equal(0, bridge.VirtualToDeviceByteCount);
        Assert.Equal(0, bridge.PendingVirtualToDeviceByteCount);
        Assert.Equal(0, bridge.QueueOverflowCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    private sealed class LastReadPort : IBridgePort
    {
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() { }
        public void Close() => _read.TrySetResult(3);
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            buffer.Span[..3].Fill(0x33);
            return new(_read.Task);
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ShutdownAccountsForPendingGroupDeferredReadAndQueueTail()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new SerialBridgeService();
        var life = new CancellationTokenSource();
        var port = new BlockedPort();
        Set(bridge, "_cancellation", life);
        Set(bridge, "_isRunning", true);
        Set(bridge, "_virtualPort", port);
        bridge.ConfigureDeviceToVirtualGrouping(10);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.True(bridge.TryEnqueueDeviceChunk(new([1, 2], start, false, 0)));
        Assert.True(bridge.TryEnqueueDeviceChunk(new([3, 4, 5], start, false, 0)));
        bridge.ConfigureDeviceToVirtualGrouping(0);
        Assert.True(bridge.TryEnqueueDeviceChunk(new([6], start, false, 0)));
        Assert.True(bridge.TryEnqueueDeviceChunk(new([7, 8], start, false, 0)));
        Set(bridge, "_writerTask", Invoke(bridge, "RunVirtualWriterAsync", port, life.Token));
        Assert.Equal(5, await port.Length.Task.WaitAsync(Deadline, token));
        Assert.Equal(2, bridge.PendingDeviceToVirtualByteCount);
        await bridge.StopAsync(token).WaitAsync(Deadline, token);
        Assert.Equal(0, bridge.PendingDeviceToVirtualByteCount);
        Assert.Equal(0, bridge.DeviceToVirtualByteCount);
        Assert.Equal(8, bridge.DroppedDeviceToVirtualByteCount);
        Assert.Equal(4, bridge.DroppedDeviceToVirtualChunkCount);
        Assert.Equal(0, bridge.ErrorCount);
    }

    private sealed class BlockedPort : IBridgePort
    {
        internal TaskCompletionSource<int> Length { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() { }
        public void Close() { }
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            Length.SetResult(buffer.Length);
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    [Fact]
    public async Task CancellationFromWaitingNotificationCannotDispatch()
    {
        await using var bridge = new SerialBridgeService();
        StartScheduler(bridge);
        using var cancel = new CancellationTokenSource();
        using var dispatched = new ManualResetEventSlim();
        bridge.ManualTxStateChanged += (_, e) =>
        {
            if (e.CurrentState != ManualTxState.WaitingForBridgeIdle) return;
            cancel.Cancel();
            // Make the scheduler runnable while the enqueue call is still publishing.
            Invoke(bridge, "SignalArbiter");
            dispatched.Wait(TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken);
        };
        var result = await bridge.QueueManualTransmitAsync(_ =>
        {
            dispatched.Set();
            return Task.CompletedTask;
        }, cancel.Token).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.Equal(ManualTransmitResult.Canceled, result);
        Assert.False(dispatched.IsSet);
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualDeadlineCoversIdleAndDriverWaitButNotAnActiveTransfer(bool waitInBridge)
    {
        await using var bridge = new SerialBridgeService(new SystemBridgeClock(), TimeSpan.FromMilliseconds(350));
        StartScheduler(bridge);
        using var gate = new SemaphoreSlim(0, 1);
        using var deadline = new CancellationTokenSource(Deadline);
        int writes = 0;
        using var queue = new SerialWriteQueue((_, _) => Interlocked.Increment(ref writes), gate);
        Set(bridge, "_deviceToVirtualWriteActive", waitInBridge);
        var manual = bridge.QueueManualTransmitAsync(
            token => queue.Enqueue(new byte[] { 1 }, token).AsTask(), deadline.Token);
        try
        {
            await Assert.ThrowsAsync<SerialQueueExpiredException>(() => manual.WaitAsync(deadline.Token));
        }
        finally { gate.Release(); }
        Assert.Equal(0, writes);
        Assert.True(bridge.IsRunning);
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
        Set(bridge, "_deviceToVirtualWriteActive", false);
        Assert.Equal(ManualTransmitResult.Sent, await bridge.QueueManualTransmitAsync(
            token => Task.Delay(450, token), deadline.Token));
    }

    [Fact]
    public async Task ShorterBridgeBudgetExpiresBehindAYoungerPhysicalRequest()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<byte>();
        using var queue = new SerialWriteQueue((bytes, token) =>
        {
            entered.TrySetResult();
            release.Wait(token);
            writes.Add(bytes.Span[0]);
        });
        var active = queue.Enqueue(new byte[] { 1 }, deadline.Token).AsTask();
        await entered.Task.WaitAsync(deadline.Token);
        var budget = SerialQueueWait.Begin(TimeSpan.FromMilliseconds(300));
        var next = queue.Enqueue(new byte[] { 2 }, deadline.Token).AsTask();
        try
        {
            var delayed = budget.DispatchAsync(
                token => queue.Enqueue(new byte[] { 3 }, token).AsTask(), deadline.Token);
            await Assert.ThrowsAsync<SerialQueueExpiredException>(() => delayed.WaitAsync(deadline.Token));
            Assert.Equal(2, queue.PendingBytes);
            Assert.False(next.IsCompleted);
        }
        finally { release.Set(); }
        await Task.WhenAll(active, next).WaitAsync(deadline.Token);
        Assert.Equal(new byte[] { 1, 2 }, writes);
    }

    [Fact]
    public async Task CallerCancellationReachesPhysicalQueueBeforeDriverDispatch()
    {
        await using var bridge = new SerialBridgeService();
        StartScheduler(bridge);
        using var gate = new SemaphoreSlim(0, 1);
        using var cancel = new CancellationTokenSource();
        var enqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        using var queue = new SerialWriteQueue((_, _) => Interlocked.Increment(ref writes), gate);
        var manual = bridge.QueueManualTransmitAsync(token =>
        {
            var send = queue.Enqueue(new byte[] { 0xA2 }, token);
            enqueued.SetResult();
            return send.AsTask();
        }, cancel.Token);
        try
        {
            await enqueued.Task.WaitAsync(Deadline, TestContext.Current.CancellationToken);
            cancel.Cancel();
        }
        finally { gate.Release(); }
        Assert.Equal(ManualTransmitResult.Canceled, await manual.WaitAsync(Deadline, TestContext.Current.CancellationToken));
        Assert.Equal(0, writes);
        Assert.True(bridge.IsRunning);
        Assert.Equal(ManualTransmitResult.Sent,
            await bridge.QueueManualTransmitAsync(_ => Task.CompletedTask, TestContext.Current.CancellationToken)
                .WaitAsync(Deadline, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedQueuesReleaseAndAccountForEveryPendingByteOnce(bool fault)
    {
        await using var bridge = new SerialBridgeService();
        Set(bridge, "_cancellation", new CancellationTokenSource());
        Set(bridge, "_isRunning", true);
        var queue = (BoundedByteQueue<byte[]>)Get(bridge, "_virtualToDeviceQueue")!;
        Assert.True(queue.TryEnqueue(new byte[1024 * 1024], 1024 * 1024));
        Assert.True(queue.TryEnqueue([1, 2], 2));
        Assert.True(bridge.TryEnqueueDeviceChunk(new([1, 2, 3], 1, false, 0)));
        if (fault) Invoke(bridge, "FaultBridge", "injected");
        await bridge.StopAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        await bridge.StopAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.Equal(0, queue.ByteCount);
        Assert.False(queue.TryDequeue(out _));
        Assert.Equal(0, bridge.PendingDeviceToVirtualByteCount);
        Assert.Equal(1024 * 1024 + 2, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(2, bridge.DroppedVirtualToDeviceChunkCount);
        Assert.Equal(3, bridge.DroppedDeviceToVirtualByteCount);
        Assert.Equal(1, bridge.DroppedDeviceToVirtualChunkCount);
        Assert.Equal(0, bridge.QueueOverflowCount);
    }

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
            Assert.False(manual.IsCompleted);
            Assert.Equal(ManualTxState.Sending, bridge.ManualTxState);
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

        Assert.Equal(ManualTransmitResult.Sent, await manual.WaitAsync(Deadline, TestContext.Current.CancellationToken));
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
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

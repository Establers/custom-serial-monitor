using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using SerialMonitor.Tools;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class NativeIntervalDeliveryTests
{
    [SerialSessionBoundaryTests.Pair1Fact]
    public async Task SlowSubscriberPreservesShortTailAndRealIdle()
    {
        SerialSessionBoundaryTests.VerifyPair();
        const int baud = 460800, idle = 15;
        int full = Win32SerialTransport.ReadLimit(idle, baud, 65536);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        foreach (var (preloaded, gap) in new[] { (false, false), (true, true), (false, true) })
        {
            await using var serial = new SerialService();
            await serial.ConnectAsync(new() { PortName = "COM4", BaudRate = baud },
                new() { UseNativeIdleTimeout = true, IdleTimeoutMs = idle }, token);
            using var sender = new Win32Peer("COM5", baud);
            sender.Open();
            var pipe = new LogPipeline(new EncodingDecoder(), new LineParser());
            pipe.ConfigureRxDisplay(RxDisplayMode.Hex, idle);
            await pipe.StartAsync(serial.ReceivedBytes, new() { Encoding = RxEncodingMode.Hex }, token);
            using var blocked = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var reads = new List<(int Bytes, long Observed, long Done, NativeReadProgress? Progress)>();
            serial.BorrowedBytesReceived += (_, chunk) =>
            {
                reads.Add((chunk.Length, chunk.GroupTimestamp, chunk.ReceivedTimestamp, chunk.Progress));
                if (reads.Count != 1) return;
                blocked.Set();
                resume.Wait(token);
            };
            int first = full + (preloaded ? 27 : 0);
            var bytes = Enumerable.Range(0, first + (preloaded ? 40 : 27)).Select(i => (byte)i).ToArray();
            long release;
            try
            {
                sender.Write(bytes.AsSpan(0, first), token);
                blocked.Wait(token);
                if (gap) await Task.Delay(40, token);
                sender.Write(bytes.AsSpan(first), token);
                await Task.Delay(60, token);
                release = Stopwatch.GetTimestamp();
            }
            finally { resume.Set(); }
            while (pipe.HexEmittedByteCount < bytes.Length) await Task.Delay(1, token);
            await serial.DisconnectAsync(token);
            await pipe.DrainAsync(token);
            var actual = new List<byte>();
            var ends = new List<int>();
            await foreach (var line in pipe.Logs.ReadAllAsync(token))
            {
                if (line.RawBytes is { } raw) actual.AddRange(raw);
                if (line.IsPartialRxTerminator) ends.Add(actual.Count);
            }
            Assert.Equal(bytes, actual);
            Assert.Equal(full, reads[0].Bytes);
            Assert.Equal(27, reads[1].Bytes);
            Assert.True(reads[1].Done < release, "The driver waited for the observer to return.");
            Assert.Equal(reads[1].Observed, reads[0].Progress!.Started);
            Assert.NotSame(reads[0].Progress, reads[1].Progress);
            Assert.Equal(gap ? new[] { first, bytes.Length } : [bytes.Length], ends);
            Assert.Equal(bytes.Length, serial.ReceivedByteCount);
            Assert.Equal(0, serial.SerialOverrunErrorCount);
            Assert.Equal(0, serial.ConnectionErrorCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullQueueUnblocksAndReturnsEveryRentalOnCancellationOrFailure(bool fault)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var lifetime = new CancellationTokenSource();
        using var blocked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var pool = new CountingPool();
        var seen = new List<byte>();
        var delivery = new NativeIntervalDelivery(read =>
        {
            using var chunk = read.Chunk;
            seen.Add(chunk.Memory.Span[0]);
            blocked.Set();
            resume.Wait(deadline.Token);
            if (fault) throw new IOException("publisher failed");
        }, lifetime.Token);
        IntervalRead Next(int i) => new(ReceivedByteChunk.Rent([(byte)i], i, false, i, pool), 0, [], [], null);
        try
        {
            delivery.Post(Next(0));
            blocked.Wait(deadline.Token);
            for (int i = 1; i <= NativeIntervalDelivery.Capacity; i++) delivery.Post(Next(i));
            var posting = Task.Run(() => delivery.Post(Next(255)), deadline.Token);
            while (pool.Rented < NativeIntervalDelivery.Capacity + 2) await Task.Delay(1, deadline.Token);
            Assert.False(posting.IsCompleted);
            if (fault) resume.Set();
            else lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => posting.WaitAsync(deadline.Token));
            Assert.True(delivery.ReadToken.IsCancellationRequested);
        }
        finally
        {
            resume.Set();
            if (fault) Assert.Throws<IOException>(delivery.Dispose);
            else delivery.Dispose();
        }
        Assert.Equal(pool.Rented, pool.Returned);
        Assert.Equal(Enumerable.Range(0, fault ? 1 : NativeIntervalDelivery.Capacity + 1).Select(x => (byte)x), seen);
    }

    [SerialSessionBoundaryTests.Pair1Fact]
    public async Task IdlePortReleasesDetachedSubscriberWithoutAnotherRead()
    {
        SerialSessionBoundaryTests.VerifyPair();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "COM4", BaudRate = 460800 },
            new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 15 }, token);
        using var sender = new Win32Peer("COM5", 460800);
        sender.Open();
        var observer = SubscribeOnce(serial);
        sender.Write([1], token);
        using (var received = await serial.ReceivedBytes.ReadAsync(token))
            Assert.Equal(1, received.Length);
        for (int i = 0; i < 8 && observer.IsAlive; i++)
        {
            await Task.Delay(20, token);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(observer.IsAlive);
        Assert.True(serial.IsConnected);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeOnce(SerialService serial)
    {
        void Capture(long generation, ReceivedByteChunk chunk) => serial.CaptureBytesReceived -= Capture;
        Action<long, ReceivedByteChunk> callback = Capture;
        serial.CaptureBytesReceived += callback;
        return new WeakReference(callback.Target);
    }

    [Fact]
    public void RemovingMulticastHandlersRetiresOnlyTheMostRecentMatchingRegistrations()
    {
        var handlers = new SerialRxSubscriptions();
        Action<long, ReceivedByteChunk> first = (_, _) => { };
        Action<long, ReceivedByteChunk> second = (_, _) => { };
        handlers.Add(first + second);
        handlers.Add(first + second);
        var before = handlers.Snapshot;
        handlers.Remove(first + second);
        Assert.Equal(2, handlers.Snapshot.Length);
        Assert.Same(before[0], handlers.Snapshot[0]);
        Assert.Same(before[1], handlers.Snapshot[1]);
        Assert.Null(before[2].Observer);
        Assert.Null(before[3].Observer);
    }

    [Fact]
    public async Task QueuedBytesCannotReachNewObserversOrAReplacementBridge()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        await using var serial = new SerialService();
        var type = typeof(SerialService);
        var session = Activator.CreateInstance(type.GetNestedType("ReceiveSession", BindingFlags.NonPublic)!,
            [1L, false, CancellationToken.None])!;
        type.GetMethod("SetCurrentReceiveSession", flags)!.Invoke(serial, [session]);
        serial.SetRawBridgePriorityEnabled(true);
        int borrowed = 0, captured = 0, forwarded = 0;
        Action<long, ReceivedByteChunk> borrow = (_, _) => borrowed++;
        Action<long, ReceivedByteChunk> capture = (_, _) => captured++;
        serial.BorrowedBytesReceived += borrow;
        serial.CaptureBytesReceived += capture;
        var first = new NativeReadProgress();
        var queued = serial.SnapshotInterval(ReceivedByteChunk.Rent([1], 100, false, 0, progress: first), 0);
        serial.SetRawBridgePriorityEnabled(false);
        serial.SetRawBridgePriorityEnabled(true);
        // Reuse the identical delegate instances for a replacement run.
        serial.BorrowedBytesReceived -= borrow;
        serial.CaptureBytesReceived -= capture;
        serial.BorrowedBytesReceived += borrow;
        serial.CaptureBytesReceived += capture;
        serial.RawBytesReceived += _ => forwarded++;
        void Publish(IntervalRead read) => type.GetMethod("DeliverInterval", flags)!.Invoke(serial, [session, read]);
        Publish(queued);
        Assert.Equal((0, 0, 0), (borrowed, captured, forwarded));
        Assert.Equal(0, serial.ConnectionErrorCount);
        Assert.Null(serial.LastError);
        Assert.True(serial.ReceivedBytes.TryRead(out var data));
        using (data) Assert.Equal(new byte[] { 1 }, data.Memory.ToArray());

        // Force parser-only loss. Only the preceding group's progress may be
        // released. The pending successor belongs to the independent reader.
        first.Begin(101);
        var next = new NativeReadProgress();
        next.ObserveFullRead(200, 201, 27);
        for (int i = 0; i < 4096; i++)
            Assert.True(serial.TryQueueBridgeLog(new ReceivedByteChunk([], 0)
                { External = new([], RxDisplayMode.Hex, RxEncodingMode.Utf8, 1) }));
        var pendingRead = serial.SnapshotInterval(ReceivedByteChunk.Rent([2], 200, false, 1, progress: next), 0);
        serial.BorrowedBytesReceived += borrow;
        serial.CaptureBytesReceived += capture;
        Publish(pendingRead);
        Assert.Equal((1, 1, 1), (borrowed, captured, forwarded));
        Assert.Equal(1, serial.BridgePriorityDroppedPipelineByteCount);
        Assert.Equal(0, first.Started);
        Assert.Equal(201, next.Started);
        Assert.Equal(27u, next.TakeFullRead(true).Queued);
        while (serial.ReceivedBytes.TryRead(out var pending)) pending.Dispose();
    }

    private sealed class CountingPool : ArrayPool<byte>
    {
        private int _rented, _returned;
        internal int Rented => Volatile.Read(ref _rented);
        internal int Returned => Volatile.Read(ref _returned);
        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rented);
            return new byte[minimumLength];
        }
        public override void Return(byte[] array, bool clearArray = false) => Interlocked.Increment(ref _returned);
    }
}

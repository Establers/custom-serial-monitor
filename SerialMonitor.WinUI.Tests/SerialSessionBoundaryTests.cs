using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Win32;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialSessionBoundaryTests
{
    [Fact]
    public void BufferedObservationIsUsedOnlyOnceAndCanBeAbandoned()
    {
        var progress = new NativeReadProgress();
        progress.ObserveFullRead(1000, 1001, 27);
        Assert.True(progress.ContinuesGroup(1000, TimeSpan.FromSeconds(1)));
        Assert.Equal(1001, progress.TakeFullRead(stillQueued: true).BufferedAt);
        Assert.Equal(0, progress.TakeFullRead(stillQueued: true).BufferedAt);

        progress.ObserveFullRead(2000, 2001, 27);
        Assert.Equal(0, progress.TakeFullRead(stillQueued: false).BufferedAt);
        Assert.Equal(0, progress.Started);
        progress.ObserveFullRead(3000, 3001, 27);
        progress.Abandon();
        Assert.Equal(0, progress.Started);
        Assert.Equal(0, progress.TakeFullRead(stillQueued: true).BufferedAt);
    }

    [Fact]
    public void BufferedTailIsOnlyUsedForGroupingAndNeverForResponseVerification()
    {
        var progress = new NativeReadProgress();
        using var chunk = ReceivedByteChunk.Rent([1, 2], 400, true, 288,
            progress: progress, firstObserved: 350, bufferedAt: 100);
        Assert.Equal(100, chunk.GroupTimestamp);
        using var capture = chunk.Snapshot(backlogSince: 200);
        Assert.Equal(350, capture.FirstObserved);
        Assert.Equal(200, capture.BacklogSince);
        Assert.Equal(400, capture.ReceivedTimestamp);
        using var immediate = ReceivedByteChunk.Rent([1], 400, false, 0, firstObserved: 350, bufferedAt: 100);
        Assert.Equal(400, immediate.GroupTimestamp);
    }

    [Pair1Fact]
    public async Task FullReadRemembersBytesAlreadyQueuedBeforeTheReaderIsDelayed()
    {
        VerifyPair();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        const int baud = 460800;
        using var sender = new SerialMonitor.Tools.Win32Peer("COM5", baud);
        using var port = new Win32SerialTransport(new() { PortName = "COM4", BaudRate = baud },
            new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 15 });
        port.Open();
        sender.Open();
        var handle = (Microsoft.Win32.SafeHandles.SafeFileHandle)typeof(Win32SerialTransport)
            .GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(port)!;
        var limit = Win32SerialTransport.ReadLimit(15, baud, 65536);
        var frame = Enumerable.Range(0, limit + 27).Select(i => (byte)i).ToArray();
        sender.Write(frame, token);
        // Verify all bytes have arrived before starting the first read.
        while (Win32SerialIo.Status(handle, out _).InQueue < frame.Length)
            await Task.Delay(1, token);
        var first = port.ReadNativeCompletion(token);
        Assert.Equal(frame[..limit], first.Bytes.ToArray());
        Assert.False(first.EndsAtNativeIdleBoundary);
        Assert.Equal(27u, Win32SerialIo.Status(handle, out _).InQueue);
        using var head = ToChunk(first, 0);
        var observed = first.Progress!.Started;
        Assert.True(observed >= first.CompletedTimestamp);
        await Task.Delay(60, token);
        var last = port.ReadNativeCompletion(token);
        Assert.Equal(frame[limit..], last.Bytes.ToArray());
        Assert.Equal(observed, last.BufferedAt);
        Assert.Equal(HexBoundaryRisk.None, last.BoundaryRisk);
        Assert.True(last.FirstObserved > observed);
        Assert.True(last.EndsAtNativeIdleBoundary);
        using var tail = ToChunk(last, limit);
        var input = Channel.CreateBounded<ReceivedByteChunk>(2);
        Assert.True(input.Writer.TryWrite(head));
        Assert.True(input.Writer.TryWrite(tail));
        input.Writer.Complete();

        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 15);
        await pipeline.StartAsync(input.Reader, new() { Encoding = RxEncodingMode.Hex }, token);
        await pipeline.DrainAsync(token);
        var actual = new List<byte>();
        await foreach (var line in pipeline.Logs.ReadAllAsync(token))
            if (line.RawBytes is { } raw) actual.AddRange(raw);
        Assert.Equal(frame, actual);
        Assert.Equal(1, pipeline.HexGroupFlushCount);

        static ReceivedByteChunk ToChunk(NativeReadCompletion read, int offset) =>
            ReceivedByteChunk.Rent(read.Bytes.Span, read.CompletedTimestamp,
                read.EndsAtNativeIdleBoundary, offset, progress: read.Progress,
                firstObserved: read.FirstObserved, bufferedAt: read.BufferedAt, boundaryRisk: read.BoundaryRisk);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void OnlyAnInlineWriteWithoutFlowControlCanAdmitRxInsideTheNativeCall(
        bool inline, bool noFlowControl, bool eligible)
    {
        using var signal = new ManualResetEvent(false);
        var clock = new Win32SerialIo.WriteClock();
        clock.BeginPart();
        var early = clock.BeginRead(signal);
        if (inline) clock.CompletedInline();
        var boundary = clock.Confirm(noFlowControl);
        Assert.Equal(eligible, early > boundary);
        Assert.True(early <= clock.ConfirmedAt);
    }

    [Fact]
    public void OnlyTheFinalPartCanSupplyTheCompletionSignal()
    {
        using var signal = new ManualResetEvent(false);
        var clock = new Win32SerialIo.WriteClock();
        clock.BeginPart();
        signal.Set();
        var previousPart = clock.BeginRead(signal);
        clock.CompletedInline();
        signal.Reset();
        clock.BeginPart();
        var duringStall = clock.BeginRead(signal);
        signal.Set();
        var valid = clock.BeginRead(signal);
        var boundary = clock.Confirm(noFlowControl: false);
        Assert.True(previousPart <= boundary && duringStall <= boundary && valid > boundary);
    }

    [Pair1Fact]
    public async Task CancelLifetimeAndImmediatelyReopenTheSamePort()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var serial = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5" }, new(), token);
        var settings = new SerialSettings { PortName = "COM4" };
        for (var i = 0; i < 5; i++)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            await serial.ConnectAsync(settings, new(), lifetime.Token);
            var previous = serial.ReceiveSessionGeneration;
            var oldReader = serial.ReceivedBytes;
            lifetime.Cancel();
            Assert.False(serial.IsConnected);
            await serial.ConnectAsync(settings, new(), token);
            await oldReader.Completion.WaitAsync(token);
            Assert.True(serial.ReceiveSessionGeneration > previous);
            await serial.SendBytesAsync([(byte)i], "", token);
            Assert.Equal(new byte[] { (byte)i }, await ReadAsync(peer, 1, token));
            await peer.SendBytesAsync([0x99], "", token);
            Assert.Equal(new byte[] { 0x99 }, await ReadAsync(serial, 1, token));
            await serial.DisconnectAsync(token);
        }
        Assert.Equal(0, serial.ConnectionErrorCount);
    }

    [Pair1Fact]
    public async Task FastReplyBeforeWriterResumesIsAcceptedButDataDuringCtsStallIsExcluded()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5", RtsEnable = true }, new(), token);
        await master.ConnectAsync(new() { PortName = "COM4", Handshake = SerialHandshakeMode.Rts }, new(), token);
        master.SetTransmitMode(SerialTransmitMode.DirectTest);
        await using var monitor = new ModbusRtuMonitorService(master);
        var port = GetPort(master);
        var field = typeof(Win32SerialTransport).GetField("_writePart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = (Func<ReadOnlyMemory<byte>, CancellationToken, int>)field.GetValue(port)!;
        var settings = new ModbusMonitorSettings { Quantity = 1, TimeoutMs = 3000 };
        var request = Convert.FromHexString("010300000001840A");
        var reply = Convert.FromHexString("010302002A399B");
        // The first round leaves the event signaled. Its signal must not
        // admit a reply while the new request is waiting for CTS.
        foreach (bool stalled in new[] { false, true })
        {
            if (stalled)
            {
                await peer.SetControlLineAsync(SerialControlLine.Rts, false, peer.ReceiveSessionGeneration, token);
                while (port.CreateControlLinePort().ReadInputs().Cts) await Task.Delay(5, token);
            }
            using var resume = new ManualResetEventSlim();
            field.SetValue(port, new Func<ReadOnlyMemory<byte>, CancellationToken, int>((bytes, ct) =>
            {
                int written = write(bytes, ct);
                resume.Wait(token);
                return written;
            }));
            var read = monitor.RunAsync(settings, false, token);
            try
            {
                if (stalled)
                {
                    while (port.PendingBytes == 0) await Task.Delay(5, token);
                    var stale = Convert.FromHexString("01030200017984");
                    await peer.SendBytesAsync(stale, "", token);
                    Assert.Equal(stale, await ReadAsync(master, stale.Length, token));
                    Assert.Equal(request.Length, peer.ReceivedByteCount);
                    await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
                }
                Assert.Equal(request, await ReadAsync(peer, request.Length, token));
                await peer.SendBytesAsync(reply, "", token);
                Assert.Equal(reply, await ReadAsync(master, reply.Length, token));
                Assert.False(read.IsCompleted);
            }
            finally { resume.Set(); }
            await read.WaitAsync(token);
            Assert.Equal(new ushort[] { 42 }, monitor.GetSnapshot().Values);
            Assert.True(master.IsConnected);
        }
    }

    [Pair1Fact]
    public async Task WriteAckAndReadbackCanFollowTheCompletionSignalWhileTheWriterIsPaused()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5" }, new(), token);
        await master.ConnectAsync(new() { PortName = "COM4" }, new(), token);
        master.SetTransmitMode(SerialTransmitMode.DirectTest);
        await using var monitor = new ModbusRtuMonitorService(master);
        var port = GetPort(master);
        var field = typeof(Win32SerialTransport).GetField("_writePart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = (Func<ReadOnlyMemory<byte>, CancellationToken, int>)field.GetValue(port)!;
        using var completed = new SemaphoreSlim(0);
        using var resume = new SemaphoreSlim(0);
        field.SetValue(port, new Func<ReadOnlyMemory<byte>, CancellationToken, int>((bytes, ct) =>
        {
            var count = write(bytes, ct);
            completed.Release();
            resume.Wait(token);
            return count;
        }));
        var operation = monitor.WriteAsync(new() { Quantity = 1, TimeoutMs = 3000 }, 0, new ushort[] { 42 }, token);
        try
        {
            foreach (var (request, response) in new[] { ("01060000002A0815", "01060000002A0815"),
                ("010300000001840A", "010302002A399B") })
            {
                await completed.WaitAsync(token);
                Assert.Equal(request, Convert.ToHexString(await ReadAsync(peer, 8, token)));
                var reply = Convert.FromHexString(response);
                await peer.SendBytesAsync(reply, "", token);
                Assert.Equal(reply, await ReadAsync(master, reply.Length, token));
                Assert.False(operation.IsCompleted);
                resume.Release();
            }
            await operation.WaitAsync(token);
            Assert.Equal(ModbusWriteState.Verified, monitor.GetSnapshot().WriteState);
        }
        finally
        {
            resume.Release(2);
            await monitor.StopAsync();
        }
    }

    [Pair1Fact]
    public async Task MatchingBytesBufferedDuringCtsStallCannotVerifyReadback()
    {
        VerifyPair();
        foreach (bool idle in new[] { false, true })
        foreach (var fresh in new[] { "none", "separate", "contiguous" })
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            await using var peer = new SerialService();
            await using var master = new SerialService();
            await peer.ConnectAsync(new() { PortName = "COM5", RtsEnable = true }, new(), token);
            await master.ConnectAsync(new() { PortName = "COM4", Handshake = SerialHandshakeMode.Rts },
                new() { UseNativeIdleTimeout = idle, IdleTimeoutMs = 8 }, token);
            master.SetTransmitMode(SerialTransmitMode.DirectTest);
            await using var monitor = new ModbusRtuMonitorService(master);
            var port = GetPort(master);
            var handle = (Microsoft.Win32.SafeHandles.SafeFileHandle)typeof(Win32SerialTransport)
                .GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(port)!;
            var lines = port.CreateControlLinePort();
            var write = Convert.FromHexString("01060000002A0815");
            var read = Convert.FromHexString("010300000001840A");
            var reply = Convert.FromHexString("010302002A399B");
            using var resume = new ManualResetEventSlim();
            var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = monitor.WriteAsync(new() { Quantity = 1, TimeoutMs = 1500 }, 0, new ushort[] { 42 }, token);
            Assert.Equal(write, await ReadAsync(peer, write.Length, token));
            await peer.SetControlLineAsync(SerialControlLine.Rts, false, peer.ReceiveSessionGeneration, token);
            while (lines.ReadInputs().Cts) await Task.Delay(2, token);
            var completed = port.LastWriteCompletedTimestamp;
            master.CaptureBytesReceived += (_, chunk) =>
            {
                if (!chunk.Memory.Span.SequenceEqual(write)) return;
                blocked.TrySetResult();
                resume.Wait(token);
            };
            try
            {
                await peer.SendBytesAsync(write, "", token);
                await blocked.Task.WaitAsync(token);
                while (port.PendingBytes == 0) await Task.Delay(2, token);
                await peer.SendBytesAsync(reply, "", token);
                while (Win32SerialIo.Status(handle, out _).InQueue < reply.Length) await Task.Delay(2, token);
                Assert.Equal(write.Length, peer.ReceivedByteCount);
                await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
                Assert.Equal(read, await ReadAsync(peer, read.Length, token));
                while (port.LastWriteCompletedTimestamp <= completed) await Task.Delay(2, token);
                if (fresh == "contiguous")
                {
                    // Keep the RX worker paused until both the old frame and
                    // the actual reply are waiting, without an empty queue.
                    await peer.SendBytesAsync(reply, "", token);
                    while (Win32SerialIo.Status(handle, out _).InQueue < 2 * reply.Length) await Task.Delay(2, token);
                }
            }
            finally { resume.Set(); }
            if (fresh == "contiguous")
            {
                await operation.WaitAsync(token);
                Assert.Equal(ModbusWriteState.Verified, monitor.GetSnapshot().WriteState);
                Assert.Equal(write.Concat(reply).Concat(reply),
                    await ReadAsync(master, write.Length + 2 * reply.Length, token));
            }
            else if (fresh == "separate")
            {
                // Ensure the older bytes reached normal recording before
                // sending a separate, valid reply to the actual readback.
                Assert.Equal(write.Concat(reply), await ReadAsync(master, write.Length + reply.Length, token));
                Assert.False(operation.IsCompleted);
                await Task.Delay(30, token);
                await peer.SendBytesAsync(reply, "", token);
                await operation.WaitAsync(token);
                Assert.Equal(ModbusWriteState.Verified, monitor.GetSnapshot().WriteState);
            }
            else
            {
                await Assert.ThrowsAsync<ModbusExchangeException>(() => operation.WaitAsync(token));
                Assert.Equal(ModbusWriteState.NotVerified, monitor.GetSnapshot().WriteState);
                Assert.False(monitor.GetSnapshot().ValuesCurrent);
            }
        }
    }

    [Pair1Fact]
    public async Task CaptureSubscriberCannotModifyAnotherCaptureOrForwardedBytes()
    {
        VerifyPair();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5" }, new(), token);
        await master.ConnectAsync(new() { PortName = "COM4" }, new(), token);
        master.SetRawBridgePriorityEnabled(true);
        byte[] input = [0x41, 0x42, 0x43];
        var captured = new List<byte>();
        var forwarded = new List<byte>();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        master.CaptureBytesReceived += (_, chunk) => chunk.Bytes[0] = 0xFF;
        master.CaptureBytesReceived += (_, chunk) => captured.AddRange(chunk.Bytes);
        master.RawBytesReceived += chunk =>
        {
            forwarded.AddRange(chunk.Bytes);
            if (forwarded.Count >= input.Length) complete.TrySetResult();
        };
        await peer.SendBytesAsync(input, "", token);
        Assert.Equal(input, await ReadAsync(master, input.Length, token));
        await complete.Task.WaitAsync(token);
        Assert.Equal(input, captured);
        Assert.Equal(input, forwarded);
    }

    private static Win32SerialTransport GetPort(SerialService serial)
    {
        var session = typeof(SerialService).GetField("_currentReceiveSession",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        return Assert.IsType<Win32SerialTransport>(session.GetType().GetProperty("Port")!.GetValue(session));
    }

    private static async Task<byte[]> ReadAsync(SerialService serial, int count, CancellationToken token)
    {
        var bytes = new List<byte>();
        while (bytes.Count < count)
        {
            using var chunk = await serial.ReceivedBytes.ReadAsync(token);
            bytes.AddRange(chunk.Memory.Span);
        }
        return bytes.ToArray();
    }

    internal static void VerifyPair()
    {
        using var names = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        foreach (var (id, port, device) in new[] { ("CNCA1", "COM4", "11"), ("CNCB1", "COM5", "21") })
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\com0com\port\" + id);
            Assert.Equal("com0com", key?.GetValue("Service"));
            using var parameters = key?.OpenSubKey("Device Parameters");
            Assert.Equal(port, parameters?.GetValue("PortName"));
            Assert.Equal(port, names?.GetValue(@"\Device\com0com" + device));
        }
    }

    public sealed class Pair1FactAttribute : FactAttribute
    {
        public Pair1FactAttribute([CallerFilePath] string? path = null, [CallerLineNumber] int line = -1)
            : base(path, line)
        {
            if (Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_COM0COM_PAIR1") != "1")
                Skip = "Opt in with SERIAL_MONITOR_TEST_COM0COM_PAIR1=1 for the verified COM4/COM5 emulator pair.";
        }
    }
}

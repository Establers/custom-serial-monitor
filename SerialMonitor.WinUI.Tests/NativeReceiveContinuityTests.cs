using System.Diagnostics;
using System.Reflection;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class NativeReceiveContinuityTests
{
    [Fact]
    public void PreemptionBetweenClockSamplesCannotBackdateDeviceInput()
    {
        var clock = new PausedClock();
        // This completion was already 4 ms old. The first wall time
        // observation is followed by a 92 ms scheduling pause.
        var stamp = ReceivedByteChunk.ResolveReceiptTime(96, clock);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(96), stamp);
    }

    private sealed class PausedClock : TimeProvider
    {
        private long _ms = 100;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _ms;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow()
        {
            var now = DateTimeOffset.UnixEpoch.AddMilliseconds(_ms);
            _ms = 192;
            return now;
        }
    }

    [Fact]
    public async Task ImmediateDecoderReplyCannotPassItsDeviceInputOrEchoBackToTheBridge()
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        using var source = new NativeSource(serial);
        await using var bridge = new BridgeLogProcessor { OrderInput = serial.TryQueueBridgeLog };
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        parser.AttachBridgeLogs(bridge);
        var capture = new List<byte>();
        var forwarded = new List<byte>();
        serial.CaptureBytesReceived += (_, chunk) => capture.AddRange(chunk.Bytes);
        serial.RawBytesReceived += chunk =>
        {
            forwarded.AddRange(chunk.Bytes);
            bridge.TryObserve("REPLY\r\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8, DateTimeOffset.Now);
        };
        serial.SetRawBridgePriorityEnabled(true);
        source.Publish("DEVICE\r\n"u8.ToArray());
        await parser.StartAsync(serial.ReceivedBytes, new(), token);
        await serial.DisconnectAsync(token);
        await parser.DrainAsync(token);
        var logs = new List<LogLine>();
        await foreach (var row in parser.Logs.ReadAllAsync(token)) logs.Add(row);
        Assert.Equal("DEVICE\r\n"u8.ToArray(), capture);
        Assert.Equal(capture, forwarded);
        Assert.Equal(new[] { "DEVICE", "REPLY" }, logs.Select(l => l.Text));
        Assert.Equal(new[] { false, true }, logs.Select(l => l.IsExternalInput));
    }

    [Theory]
    [InlineData(RxDisplayMode.Terminal, true)]
    [InlineData(RxDisplayMode.Hex, true)]
    [InlineData(RxDisplayMode.Terminal, false)]
    [InlineData(RxDisplayMode.Hex, false)]
    public async Task OverrunSeparatesRuleInputButPressureAlonePreservesIt(RxDisplayMode mode, bool loss)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var serial = new SerialService();
        using var source = new NativeSource(serial);
        var match = mode == RxDisplayMode.Hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;
        var pattern = mode == RxDisplayMode.Hex ? "46 41 55 4C 54" : "FAULT";
        await using var detector = new EventDetector();
        EventRule[] rules = [new() { Mode = match, Keyword = pattern, TriggerSequenceName = "Recover" }];
        await detector.StartAsync(rules, new(), token);
        detector.UpdateRuleMode(match);
        var pipe = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipe.ConfigureRxDisplay(mode, 5000);
        await pipe.StartAsync(serial.ReceivedBytes, new(), token);
        var errors = new List<string>();
        pipe.Error += (_, message) => errors.Add(message);
        source.Publish("FA"u8.ToArray());
        source.Report(loss ? Win32SerialTransport.DecodeErrors(1) : SerialLineError.RXOver);
        source.Publish("ULT\r\n"u8.ToArray(), idle: true);
        source.Publish("FAULT\r\n"u8.ToArray(), idle: true);
        await serial.DisconnectAsync(token);
        await pipe.DrainAsync(token);
        var lines = new List<LogLine>();
        await foreach (var line in pipe.Logs.ReadAllAsync(token))
        {
            lines.Add(line);
            Assert.True(detector.TryEnqueue(line));
        }
        await detector.StopAsync(token);
        Assert.Equal(loss ? 1 : 0, serial.SerialOverrunErrorCount);
        Assert.Equal(loss ? 1 : 2, detector.DetectedEventCount);
        Assert.Equal(loss ? 0 : 1, detector.CoalescedSequenceTriggerCount);
        Assert.True(detector.SequenceTriggerEvents.TryRead(out _));
        Assert.Equal(loss, lines.Any(l => l.IsRxStreamBoundary));
        Assert.Equal(loss ? 1 : 0, errors.Count);
        Assert.Equal(14, pipe.ProcessedRxByteCount);
    }

    [Fact]
    public async Task AFullReadAndItsInFlightTailRemainOneBridgeGroup()
    {
        await using var serial = new SerialService();
        using var source = new NativeSource(serial);
        var grouper = new BridgeDeviceChunkGrouper();
        var chunks = new List<BridgeRxChunk>();
        serial.RawBytesReceived += chunk => chunks.Add(chunk with { DeviceToVirtualGroupTimeoutMs = 40 });
        serial.SetRawBridgePriorityEnabled(true);
        var progress = new NativeReadProgress();
        long start = Stopwatch.GetTimestamp();
        long ms = Stopwatch.Frequency / 1000;
        progress.Begin(start);
        source.Publish(new byte[192], progress: progress, timestamp: start + ms);
        grouper.Append(chunks[0]);
        progress.Begin(start + 2 * ms);
        Assert.Null(grouper.GetImmediateFlushReason(start + 42 * ms));
        Assert.Equal(BridgeGroupFlushReason.MaximumLatency, grouper.GetImmediateFlushReason(start + 102 * ms));
        source.Publish([1, 2], true, progress, start + 46 * ms);
        Assert.Null(grouper.GetFlushReasonBeforeAppend(chunks[1]));
        grouper.Append(chunks[1]);
        Assert.Equal(BridgeGroupFlushReason.NativeIdleBoundary, grouper.GetImmediateFlushReason(start + 46 * ms));
        var grouped = grouper.BuildAndReset(BridgeGroupFlushReason.NativeIdleBoundary);
        Assert.Equal(194, grouped.Bytes.Length);
        Assert.Equal(new byte[] { 1, 2 }, grouped.Bytes[192..]);
        grouper.Append(chunks[0]);
        progress.Abandon();
        Assert.Equal(BridgeGroupFlushReason.IdleTimeout, grouper.GetImmediateFlushReason(start + 42 * ms));
        progress.Begin(start + 45 * ms);
        Assert.Equal(BridgeGroupFlushReason.IdleTimeout, grouper.GetImmediateFlushReason(start + 46 * ms));
        while (serial.ReceivedBytes.TryRead(out var chunk)) chunk.Dispose();
    }

    [Fact]
    public async Task BoundaryWarningsReachCaptureAndSessionDiagnosticsWithoutMarkingLoss()
    {
        await using var serial = new SerialService();
        using var source = new NativeSource(serial);
        var captures = new List<ReceivedByteChunk>();
        serial.CaptureBytesReceived += (_, chunk) => captures.Add(chunk);
        foreach (var risk in new[] { HexBoundaryRisk.PossibleSplit, HexBoundaryRisk.PossibleMerge })
        {
            source.Publish([1, 2], idle: true, risk: risk);
            Assert.True(serial.ReceivedBytes.TryRead(out var next));
            using (next)
            {
                Assert.Equal(risk, next.BoundaryRisk);
                Assert.Equal(risk, captures[^1].BoundaryRisk);
                Assert.True(next.EndsAtNativeIdleBoundary);
                Assert.False(next.FollowsOverrun);
            }
        }
        Assert.Contains("splits 1, possible merges 1", serial.RxTiming!.HexBoundarySummary());
        Assert.Equal(0, serial.SerialOverrunErrorCount);
        Assert.Equal(4, serial.ReceivedByteCount);
    }

    // Drive the same publication path as the native worker without opening a
    // device or depending on Windows scheduling to produce a particular error.
    private sealed class NativeSource : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly SerialService _serial;
        private readonly object _session;
        private readonly Win32SerialTransport _port = new(new(), new());

        public NativeSource(SerialService serial)
        {
            _serial = serial;
            var type = typeof(SerialService).GetNestedType("ReceiveSession", BindingFlags.NonPublic)!;
            _session = Activator.CreateInstance(type, [1L, false, CancellationToken.None])!;
            type.GetProperty("Port")!.SetValue(_session, _port);
            typeof(SerialService).GetMethod("SetCurrentReceiveSession", Flags)!.Invoke(serial, [_session]);
        }

        public void Report(SerialLineError error) =>
            typeof(SerialService).GetMethod("OnSerialErrorReceived", Flags)!.Invoke(_serial, [_port, error]);

        public void Publish(byte[] bytes, bool idle = false, NativeReadProgress? progress = null, long? timestamp = null,
            HexBoundaryRisk risk = HexBoundaryRisk.None)
        {
            var read = new NativeReadCompletion(bytes, timestamp ?? Stopwatch.GetTimestamp(), idle, false,
                progress, progress?.Started ?? 0, BoundaryRisk: risk);
            typeof(SerialService).GetMethod("PublishNative", Flags)!.Invoke(_serial, [_session, read, CancellationToken.None]);
        }

        public void Dispose() => _port.Dispose();
    }
}

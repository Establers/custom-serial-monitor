using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class BridgeDuplexTests
{
    [Fact]
    public async Task HexEventTimeTracksTheReadCompletingEachExternalPattern()
    {
        var token = TestContext.Current.CancellationToken;
        await using var processor = new BridgeLogProcessor(TimeSpan.FromSeconds(2));
        var first = DateTimeOffset.Now;
        var second = first.AddMilliseconds(5);
        Assert.True(processor.TryObserve([0xAA, 0x55, 0xAA], RxDisplayMode.Hex, RxEncodingMode.Utf8, first));
        Assert.True(processor.TryObserve([0x55], RxDisplayMode.Hex, RxEncodingMode.Utf8, second));
        await processor.FlushAsync(token);
        var row = await processor.Logs.ReadAsync(token);
        Assert.Equal(first, row.Timestamp);
        await using var detector = new EventDetector { CaptureEventDetails = false };
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        await detector.StartAsync(new EventRule[] { new() { Keyword = "AA 55", Mode = LogRuleMatchMode.Hex,
            MatchDirection = EventMatchDirection.ExternalTx } }, new(), token);
        Assert.True(detector.TryEnqueue(row));
        await detector.StopAsync(token);
        var stats = Assert.Single(detector.Statistics.Read(-1)!.Rows);
        Assert.Equal(2, stats.Count);
        Assert.Equal(first, stats.First);
        Assert.Equal(second, stats.Latest);
    }

    [Theory]
    [InlineData(HighlightMatchDirection.DeviceRx, "device")]
    [InlineData(HighlightMatchDirection.ExternalTx, "external")]
    public void SourceScopedRulesAreNotReportedAsBothDirections(HighlightMatchDirection direction, string expected)
    {
        var args = JsonSerializer.SerializeToElement(new { });
        var token = TestContext.Current.CancellationToken;
        var page = AutomationRuleLibrary.Page(new LogRule[] { new() { Keyword = "OK", MatchDirection = direction } }, args, token);
        var stats = new EventStatistics();
        var now = DateTimeOffset.Now;
        stats.Record(new EventRule { Keyword = "OK", MatchDirection = (EventMatchDirection)direction }, now, stats.ResetGeneration);
        var report = new AutomationEventStatistics().Read(stats, new("collecting", "terminal", 0, 0, 0), args, now, token);
        foreach (var row in new[] { JsonSerializer.SerializeToElement(page, AutomationJson.Options).GetProperty("rules")[0],
                     JsonSerializer.SerializeToElement(report, AutomationJson.Options).GetProperty("rows")[0] })
        {
            Assert.Equal("rx", row.GetProperty("direction").GetString());
            Assert.Equal(expected, row.GetProperty("rxSource").GetString());
        }
    }

    [Fact]
    public async Task CoalescedQueriesStayDistinctAndKeepTheirOriginalBytes()
    {
        var token = TestContext.Current.CancellationToken;
        await using var processor = new BridgeLogProcessor();
        var packet = "QRY-1\r\nQRY-2\n한글\r\n"u8.ToArray();
        Assert.True(processor.TryEnqueue(packet, RxDisplayMode.Terminal, RxEncodingMode.Utf8));
        await processor.FlushAsync(token);
        var lines = new List<LogLine>();
        while (processor.Logs.TryRead(out var row)) lines.Add(row);
        Assert.Equal(new[] { "QRY-1", "QRY-2", "한글" }, lines.Select(row => row.Text));
        Assert.Equal(packet, lines.SelectMany(line => line.RawBytes!));
        Assert.All(lines, line => Assert.True(line.IsExternalInput));
    }

    [Theory]
    [InlineData(RxDisplayMode.Hex, "41 4C 41 52 4D")]
    [InlineData(RxDisplayMode.Terminal, "^ALARM$")]
    public async Task DeviceTrafficDoesNotEndAnExternalReadInProgress(RxDisplayMode mode, string keyword)
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(2));
        var active = mode == RxDisplayMode.Hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        detector.UpdateRuleMode(active);
        await detector.StartAsync(new EventRule[] { new() { Keyword = keyword, Mode = active,
            MatchDirection = EventMatchDirection.ExternalTx, UseRegex = mode == RxDisplayMode.Terminal } }, new(), token);
        var first = DateTimeOffset.Now;
        foreach (var (part, offset) in new[] { ("AL", 0), ("ARM\r\n", 1), ("AL", 5), ("ARM\r\n", 4000) })
        {
            Assert.True(bridge.TryObserve(System.Text.Encoding.ASCII.GetBytes(part), mode, RxEncodingMode.Utf8,
                first.AddMilliseconds(offset)));
            await bridge.FlushAsync(interleaved: true, token);
            while (bridge.Logs.TryRead(out var row)) Assert.True(detector.TryEnqueue(row));
            Assert.True(detector.TryEnqueue(LogLine.Rx("ALARM", "ALARM"u8.ToArray(), contentMode: active)));
        }
        await bridge.FlushAsync(token);
        while (bridge.Logs.TryRead(out var row)) Assert.True(detector.TryEnqueue(row));
        await detector.StopAsync(token);
        Assert.Equal(1, detector.Statistics.Total);
    }

    [Fact]
    public async Task FullParserQueueCannotDiscardAlreadyAcceptedExternalInput()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Channel.CreateBounded<ReceivedByteChunk>(1);
        await using var processor = new BridgeLogProcessor { OrderInput = source.Writer.TryWrite };
        Assert.True(processor.TryEnqueue([1, 2], RxDisplayMode.Hex, RxEncodingMode.Utf8));
        Assert.False(processor.TryEnqueue([3, 4], RxDisplayMode.Hex, RxEncodingMode.Utf8));
        await processor.AdmitAsync((await source.Reader.ReadAsync(token)).External!, token);
        Assert.True(processor.TryEnqueue([5, 6], RxDisplayMode.Hex, RxEncodingMode.Utf8));
        await processor.AdmitAsync((await source.Reader.ReadAsync(token)).External!, token);
        Assert.Equal(2, await processor.FlushAsync(token));
        Assert.Equal(2, processor.DroppedInputByteCount);
        var before = await processor.Logs.ReadAsync(token);
        var after = await processor.Logs.ReadAsync(token);
        Assert.Equal(new byte[] { 1, 2 }, before.RawBytes);
        Assert.Equal(new byte[] { 5, 6 }, after.RawBytes);
        Assert.NotEqual(before.RxStreamId, after.RxStreamId);
    }

    [Theory]
    [InlineData(RxDisplayMode.Hex)]
    [InlineData(RxDisplayMode.Terminal)]
    public async Task ParserOrdersBufferedInputBeforeRequestAndImmediateReply(RxDisplayMode mode)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var source = Channel.CreateBounded<ReceivedByteChunk>(10);
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(3)) { OrderInput = source.Writer.TryWrite };
        parser.AttachBridgeLogs(bridge);
        parser.ConfigureRxDisplay(mode, 5000);
        await parser.StartAsync(source.Reader, new(), token);
        var first = ReceivedByteChunk.Capture("ABC"u8.ToArray());
        Assert.True(source.Writer.TryWrite(first));
        var stamp = DateTimeOffset.Now;
        Assert.True(bridge.TryObserve("QRY\r\n"u8.ToArray(), mode, RxEncodingMode.Utf8, stamp));
        var reply = ReceivedByteChunk.Capture("ACK\r\n"u8.ToArray());
        Assert.True(source.Writer.TryWrite(reply));
        source.Writer.Complete();
        await parser.DrainAsync(token);
        var emitted = await bridge.FlushAsync(token);
        Assert.Equal(mode == RxDisplayMode.Hex ? 2 : 1, emitted); // Includes a HEX group terminator.
        var rows = new List<LogLine>();
        while (parser.Logs.TryRead(out var row))
            if (!row.IsPartialRxTerminator) rows.Add(row);
        Assert.Equal(new[] { false, true, false }, rows.Select(r => r.IsExternalInput));
        Assert.Equal(new[] { first.ReceivedAt, stamp, reply.ReceivedAt }, rows.Select(r => r.Timestamp));
        // The Terminal parser consumes device line endings as delimiters.
        Assert.Equal(mode == RxDisplayMode.Hex ? "ABCQRY\r\nACK\r\n" : "ABCQRY\r\nACK",
            string.Concat(rows.Select(r => System.Text.Encoding.ASCII.GetString(r.RawBytes!))));
        Assert.Equal(first.Length + reply.Length, parser.ProcessedRxByteCount);
        Assert.Equal(0, bridge.DroppedOutputLineCount + bridge.DroppedInputChunkCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceAndExternalRulesKeepSeparateTerminalLines(bool regex)
    {
        var token = TestContext.Current.CancellationToken;
        var lines = new[]
        {
            LogLine.Rx("AL", sequenceNumber: 1, isPartialRxSegment: true).OnStream(1),
            LogLine.Rx("AL", sequenceNumber: 1, isPartialRxSegment: true).OnStream(2, external: true),
            LogLine.Rx("ERT", sequenceNumber: 2).OnStream(1),
            LogLine.Rx("ARM", sequenceNumber: 2).OnStream(2, external: true)
        };
        string Pattern(string text) => regex ? "^" + text + "$" : text;
        var device = EventMatchDirection.DeviceRx;
        var external = EventMatchDirection.ExternalTx;
        await using var detector = new EventDetector();
        var rules = new EventRule[]
        {
            new() { Name = "device", Keyword = Pattern("ALERT"), UseRegex = regex, MatchDirection = device },
            new() { Name = "app", Keyword = Pattern("ALARM"), UseRegex = regex, MatchDirection = external, TriggerSequenceName = "Do not echo" },
            new() { Name = "wrong device", Keyword = Pattern("ALARM"), UseRegex = regex, MatchDirection = device },
            new() { Name = "wrong app", Keyword = Pattern("ALERT"), UseRegex = regex, MatchDirection = external }
        };
        await detector.StartAsync(rules, new(), token);
        foreach (var line in lines) Assert.True(detector.TryEnqueue(line));
        await detector.StopAsync(token);
        Assert.Equal(new[] { "app", "device" }, detector.Statistics.Read(-1)!.Rows.Select(r => r.Rule.Name).Order());
        Assert.False(detector.SequenceTriggerEvents.TryRead(out _));
        var view = new LogViewModel(50);
        var filter = new HighlightRule { Keyword = Pattern("ALARM"), UseRegex = regex, ForegroundColor = "Red",
            MatchDirection = (HighlightMatchDirection)external, UseAsViewFilter = true };
        view.SetHighlightRules(new[] { filter });
        view.AddRange(lines);
        await view.SetViewFiltersAsync(new[] { filter }, token);
        Assert.Equal("ALARM", Assert.Single(view.GetVisibleSearchContentSnapshot()).PayloadText);
        Assert.Contains("\u001b[31m", view.GetVisibleTextSnapshot());
    }

    [Fact]
    public async Task InterleavedDeviceRecordsCannotEraseBridgeTailOrCompleteItsPattern()
    {
        var token = TestContext.Current.CancellationToken;
        await using var processor = new BridgeLogProcessor();
        var request = new byte[260];
        Convert.FromHexString("DEADBEEF").CopyTo(request, 254);
        Assert.True(processor.TryEnqueue(request, RxDisplayMode.Hex, RxEncodingMode.Utf8));
        await processor.FlushAsync(token);
        var lines = new[]
        {
            LogLine.Rx("A", [0x11, 0x22], 1, true, contentMode: LogRuleMatchMode.Hex).OnStream(900),
            await processor.Logs.ReadAsync(token),
            LogLine.Rx("B", [0x33, 0x44], 2, contentMode: LogRuleMatchMode.Hex).OnStream(900),
            await processor.Logs.ReadAsync(token)
        };

        var wanted = new[] { "DE AD BE EF", "11 22 33 44" };
        var rules = wanted.Append("DE AD 33 44").ToArray();
        await using var detector = new EventDetector { CaptureEventDetails = false };
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        await detector.StartAsync(rules.Select(keyword => new EventRule
            { Name = keyword, Keyword = keyword, Mode = LogRuleMatchMode.Hex }).ToArray(), new(), token);
        foreach (var line in lines) Assert.True(detector.TryEnqueue(line));
        await detector.StopAsync(token);
        Assert.Equal(2, detector.Statistics.Total);
        Assert.Equal(wanted.Order(), detector.Statistics.Read(-1)!.Rows.Select(row => row.Rule.Name).Order());

        var view = new LogViewModel(40);
        view.SetRxDisplayMode(RxDisplayMode.Hex);
        var filters = wanted.Select(keyword => new HighlightRule
            { Keyword = keyword, Mode = LogRuleMatchMode.Hex, UseAsViewFilter = true, ForegroundColor = "Red" }).ToArray();
        view.SetHighlightRules(filters);
        view.AddRange(lines);
        Assert.Contains("\u001b[31m", view.GetVisibleTextSnapshot());
        await view.SetViewFiltersAsync(filters, token);
        foreach (var keyword in wanted)
            Assert.Contains(view.GetVisibleSearchContentSnapshot(), row => row.PayloadText.Contains(keyword));
        view.RefreshVisibleFormatting();
        foreach (var keyword in wanted)
            Assert.Contains(view.GetVisibleSearchContentSnapshot(), row => row.PayloadText.Contains(keyword));
    }

    [Fact]
    public async Task BridgeTimeIsInputTimeEvenWhenLogFlushIsDelayed()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(5));
        Assert.True(bridge.TryEnqueue("QRY\r\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
        var beforeReply = DateTimeOffset.Now;
        await Task.Delay(25, token);
        await bridge.FlushAsync(token);
        Assert.True((await bridge.Logs.ReadAsync(token)).Timestamp <= beforeReply);
    }

    [Fact]
    public async Task RawForwardingNeverWaitsToReplayTheReceiveClock()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock();
        await using var bridge = new SerialBridgeService(clock);
        var port = new Port();
        var replay = new BridgeGapReplayer(clock);
        var write = typeof(SerialBridgeService).GetMethod("WriteDeviceChunkToVirtualAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var stamp in new long[] { 1, 5, 100 })
            await (Task)write.Invoke(bridge, [port, replay, new BridgeRxChunk([0, (byte)stamp, 255], stamp, false, 0), token])!;
        Assert.Equal(new byte[] { 0, 1, 255, 0, 5, 255, 0, 100, 255 }, port.Output);
        Assert.Equal(0, clock.Delays);
    }

    private sealed class Clock : IBridgeClock
    {
        public int Delays { get; private set; }
        public long Frequency => 1000;
        public long GetTimestamp() => 1;
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            Delays++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Port : IBridgePort
    {
        public readonly List<byte> Output = new();
        public void Open() { }
        public void Close() { }
        public void Dispose() { }
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            Output.AddRange(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}

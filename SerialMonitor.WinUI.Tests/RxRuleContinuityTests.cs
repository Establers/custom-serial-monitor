using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class RxRuleContinuityTests
{
    [Fact]
    public async Task CompleteLineMatchesAreSharedWithoutLeakingAcrossFiltersOrCaseOptions()
    {
        var token = TestContext.Current.CancellationToken;
        const string pattern = "^ALARM$";
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(new EventRule[] { new() { Keyword = pattern, UseRegex = true } }, new(), token);
        var view = new LogViewModel(40);
        var highlight = new HighlightRule { Keyword = pattern, UseRegex = true, ForegroundColor = "Red", UseAsViewFilter = true };
        view.SetHighlightRules(new[] { highlight });
        view.SetViewFilter(highlight);
        var receipt = new RuleReceiptSource(() => detector.CurrentPlan, () => view.CurrentHighlights);
        var line = LogLine.Rx("alarm").OnStream(1, receipt.Capture());
        Assert.True(detector.TryEnqueue(line));
        await detector.StopAsync(token);
        Assert.Equal(1, detector.Statistics.Total);
        view.AddRange(new[] { line });
        Assert.Contains("\u001b[31m", view.GetVisibleTextSnapshot());
        highlight.CaseSensitive = true;
        await view.SetViewFiltersAsync(new[] { highlight }, token);
        Assert.Empty(view.GetVisibleSearchContentSnapshot());
        highlight.CaseSensitive = false;
        await view.SetViewFiltersAsync(new[] { highlight }, token);
        Assert.Equal("alarm", Assert.Single(view.GetVisibleSearchContentSnapshot()).PayloadText);
    }

    [Theory]
    [InlineData(RxDisplayMode.Terminal)]
    [InlineData(RxDisplayMode.Hex)]
    public async Task BridgeRuleEditPreservesPendingBytesAndCannotArmAnEarlierRecord(RxDisplayMode mode)
    {
        var token = TestContext.Current.CancellationToken;
        var match = mode == RxDisplayMode.Hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;
        var keyword = mode == RxDisplayMode.Hex ? "4F 4C 44" : "OLD";
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(Array.Empty<EventRule>(), new(), token);
        detector.UpdateRuleMode(match);
        var view = new LogViewModel(40);
        view.SetRxDisplayMode(mode);
        await using var bridge = new BridgeLogProcessor
        {
            RuleSource = new RuleReceiptSource(() => detector.CurrentPlan, () => view.CurrentHighlights)
        };
        Assert.True(bridge.TryEnqueue("OLD"u8.ToArray(), mode, RxEncodingMode.Utf8));
        detector.UpdateRules(new EventRule[] { new() { Keyword = keyword, Mode = match, TriggerSequenceName = "New" } });
        view.SetHighlightRules(new HighlightRule[] { new() { Keyword = keyword, Mode = match, ForegroundColor = "Red" } });
        Assert.True(bridge.TryEnqueue("NEW"u8.ToArray(), mode, RxEncodingMode.Utf8));
        await bridge.FlushAsync(token);
        var rows = new List<LogLine>();
        while (bridge.Logs.TryRead(out var row))
        {
            rows.Add(row);
            Assert.True(detector.TryEnqueue(row));
        }
        view.AddRange(rows);
        await detector.StopAsync(token);
        Assert.Equal("OLDNEW"u8.ToArray(), rows.SelectMany(r => r.RawBytes!));
        Assert.Equal(0, view.HighlightedLineCount);
        Assert.Equal(0, detector.DetectedEventCount);
        Assert.False(detector.SequenceTriggerEvents.TryRead(out _));
    }

    [Fact]
    public async Task AStaleSessionActionCannotBeReusedAfterReconnect()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(new EventRule[] { new() { Keyword = "GO", TriggerSequenceName = "Test" } }, new(), token);
        Assert.True(detector.TryEnqueue(LogLine.Rx("GO")));
        var trigger = await detector.SequenceTriggerEvents.ReadAsync(token);
        Assert.True(detector.IsCurrent(trigger));
        detector.ChangeSession();
        Assert.False(detector.IsCurrent(trigger));
        Assert.True(detector.TryEnqueue(LogLine.Rx("GO")));
        Assert.True(detector.IsCurrent(await detector.SequenceTriggerEvents.ReadAsync(token)));
    }

    [Fact]
    public async Task BridgeCannotCompleteADeviceKeywordOrHighlight()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var source = Channel.CreateBounded<ReceivedByteChunk>(4);
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        await pipeline.StartAsync(source.Reader, new(), token);
        source.Writer.TryWrite(ReceivedByteChunk.Capture("FA"u8.ToArray()));
        var first = await pipeline.Logs.ReadAsync(token);
        Assert.True(first.IsPartialRxSegment);
        source.Writer.Complete();
        await pipeline.DrainAsync(token);
        await using var bridge = new BridgeLogProcessor();
        Assert.True(bridge.TryEnqueue("ULT"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
        await bridge.FlushAsync(token);
        var second = await bridge.Logs.ReadAsync(token);
        Assert.Equal(LogDirection.Rx, second.Direction);
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(new EventRule[] { new() { Keyword = "FAULT", TriggerSequenceName = "Recover" } }, new(), token);
        Assert.True(detector.TryEnqueue(first));
        Assert.True(detector.TryEnqueue(second));
        await detector.StopAsync(token);
        Assert.Equal(0, detector.DetectedEventCount);
        Assert.False(detector.SequenceTriggerEvents.TryRead(out _));
        var view = new LogViewModel(50);
        var rule = new HighlightRule { Keyword = "FAULT", ForegroundColor = "Red", UseAsViewFilter = true };
        view.SetHighlightRules(new[] { rule });
        view.AddRange(new[] { first, second });
        Assert.Equal(0, view.HighlightedLineCount);
        Assert.Equal(new[] { "FA", "ULT" }, view.GetVisibleSearchContentSnapshot().Select(row => row.PayloadText));
        await view.SetViewFiltersAsync(new[] { rule }, token);
        Assert.Empty(view.GetVisibleSearchContentSnapshot());
    }

    [Theory]
    [InlineData(252)]
    [InlineData(254)]
    [InlineData(256)]
    public async Task BridgeHexCapDoesNotLoseOrDuplicateMatches(int offset)
    {
        var token = TestContext.Current.CancellationToken;
        var bytes = new byte[260];
        Convert.FromHexString("DEADBEEF").CopyTo(bytes, offset);
        await using var bridge = new BridgeLogProcessor();
        Assert.True(bridge.TryEnqueue(bytes, RxDisplayMode.Hex, RxEncodingMode.Utf8));
        await bridge.FlushAsync(token);
        var rows = new List<LogLine>();
        while (bridge.Logs.TryRead(out var row)) rows.Add(row);
        Assert.Equal(new[] { 256, 4 }, rows.Select(row => row.RawBytes!.Length));
        Assert.Equal(bytes, rows.SelectMany(row => row.RawBytes!));
        const string pattern = "DE AD BE EF";
        await using var detector = new EventDetector { CaptureEventDetails = false };
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        await detector.StartAsync(new EventRule[] { new() { Keyword = pattern, Mode = LogRuleMatchMode.Hex } }, new(), token);
        foreach (var line in rows) Assert.True(detector.TryEnqueue(line));
        await detector.StopAsync(token);
        Assert.Equal(1, detector.Statistics.Total);
        var view = new LogViewModel(50);
        view.SetRxDisplayMode(RxDisplayMode.Hex);
        var rule = new HighlightRule { Keyword = pattern, Mode = LogRuleMatchMode.Hex, UseAsViewFilter = true, ForegroundColor = "Red" };
        view.SetHighlightRules(new[] { rule });
        view.SetViewFilter(rule);
        view.AddRange(rows);
        Assert.Contains(pattern, Assert.Single(view.GetVisibleSearchContentSnapshot()).PayloadText);
        view.RefreshVisibleFormatting();
        Assert.Contains(pattern, Assert.Single(view.GetVisibleSearchContentSnapshot()).PayloadText);
    }

    [Fact]
    public async Task QueuedRxKeepsItsOriginalRulesAndMode()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        await detector.StartAsync(new EventRule[] { new() { Keyword = "AA", Mode = LogRuleMatchMode.Hex } }, new(), token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var once = 0;
        detector.StatusChanged += (_, _) =>
        {
            if (detector.LastHexRuleMatchName is null || Interlocked.Exchange(ref once, 1) != 0) return;
            entered.TrySetResult();
            release.Wait(token);
        };
        try
        {
            Assert.True(detector.TryEnqueue(LogLine.Rx("AA", [0xAA], 1, contentMode: LogRuleMatchMode.Hex)));
            await entered.Task.WaitAsync(token);
            Assert.True(detector.TryEnqueue(LogLine.Rx("AA", [0xAA], 2, contentMode: LogRuleMatchMode.Hex)));
            Assert.True(detector.TryEnqueue(LogLine.Rx("GO", [0xBB], 3, contentMode: LogRuleMatchMode.Hex)));
            detector.UpdateRules(new EventRule[] { new() { Keyword = "GO", TriggerSequenceName = "New" } });
            detector.UpdateRuleMode(LogRuleMatchMode.Terminal);
        }
        finally { release.Set(); }
        await detector.StopAsync(token);
        Assert.False(detector.SequenceTriggerEvents.TryRead(out _));
        var group = Assert.Single(detector.Statistics.Read(-1)!.Rows);
        Assert.Equal("AA", group.Rule.Keyword);
        Assert.Equal(2, group.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColorOnlyChangePreservesSplitKeywordAndRegex(bool regex)
    {
        var token = TestContext.Current.CancellationToken;
        var pattern = regex ? "^FAULT$" : "FAULT";
        var rule = new EventRule { Keyword = pattern, UseRegex = regex, HighlightColor = "Red" };
        var color = new HighlightRule { Keyword = pattern, UseRegex = regex, ForegroundColor = "Red" };
        var log = new LogViewModel(50);
        log.SetHighlightRules(new[] { color });
        await using var detector = new EventDetector();
        await detector.StartAsync(new[] { rule }, new(), token);
        var left = LogLine.Rx("FA", sequenceNumber: 1, isPartialRxSegment: true);
        Assert.True(detector.TryEnqueue(left));
        log.AddRange(new[] { left });
        rule.HighlightColor = color.ForegroundColor = "Yellow";
        detector.UpdateRules(new[] { rule });
        log.SetHighlightRules(new[] { color });
        var right = LogLine.Rx("ULT", sequenceNumber: 2);
        Assert.True(detector.TryEnqueue(right));
        log.AddRange(new[] { right });
        await detector.StopAsync(token);
        Assert.Equal(1, detector.DetectedEventCount);
        Assert.Equal("FAULT", Assert.Single(log.GetVisibleSearchContentSnapshot()).PayloadText);
        Assert.Contains("\u001b[33m", log.GetVisibleTextSnapshot());
        log.RefreshVisibleFormatting();
        Assert.Equal("FAULT", Assert.Single(log.GetVisibleSearchContentSnapshot()).PayloadText);
        Assert.Contains("\u001b[33m", log.GetVisibleTextSnapshot());
    }
}

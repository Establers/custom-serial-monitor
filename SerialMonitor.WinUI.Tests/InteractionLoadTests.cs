using System.Collections.Specialized;
using System.Diagnostics;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class InteractionLoadTests
{
    [Fact]
    public async Task CopySinceLastMarkerIgnoresMarkerTextInsideRxAndTx()
    {
        var log = new LogViewModel(100);
        log.SetShowTimestampInLogView(false);
        var token = TestContext.Current.CancellationToken;
        log.AddRange(new[] { LogLine.Rx("MARK > echoed command") });
        Assert.Null(await LogCopyText.PrepareAsync(log, LogDirection.Mark, token));

        log.AddRange(new[] { LogLine.Mark("real"), LogLine.Rx("reply MARK > x"), LogLine.Tx("MARK > y") });
        var copy = await LogCopyText.PrepareAsync(log, LogDirection.Mark, token);
        Assert.Equal(new LogCopyText("MARK > real\r\nRX < reply MARK > x\r\nTX > MARK > y", 3), copy);
    }

    [Fact]
    public void CapturingSearchWhileReceivingDoesNotCopyEveryRetainedRecord()
    {
        var log = new LogViewModel(100_000);
        var lines = Enumerable.Repeat(LogLine.Rx("payload"), 1000).ToArray();
        for (var i = 0; i < 100; i++) log.AddRange(lines);
        var frozen = log.GetVisibleSearchContentSnapshot();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = log.GetVisibleSearchContentSnapshot();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        log.AddRange(lines);
        Assert.Equal(1, frozen[0].LineId);
        Assert.Equal(100_000, snapshot[^1].LineId);
        Assert.Equal(1001, log.GetVisibleSearchContentSnapshot()[0].LineId);
        Assert.InRange(bytes, 0, 64 * 1024);
    }

    [Fact]
    public void CaptureSurvivesAnOpenLineGrowingPageRolloverFilterAndClear()
    {
        var log = new LogViewModel(1300);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        var data = Enumerable.Range(1, 2047).Select(i => LogLine.Rx($"line {i}")).ToArray();
        log.AddRange(data);
        log.AddRange(new[] { LogLine.Rx("open", isPartialRxSegment: true) });
        var first = log.GetVisibleSearchContentSnapshot();
        log.AddRange(new[] { LogLine.Rx(" end") });
        var second = log.GetVisibleSearchContentSnapshot();
        log.AddRange(data);
        log.SetViewFilter(new HighlightRule { Keyword = "line 123" });
        log.Clear();
        log.AddRange(data);
        Assert.Equal("open", first[^1].FullText);
        Assert.Equal("open end", second[^1].FullText);
        Assert.Equal(1300, first.Count);
        for (int i = 0; i < first.Count - 1; i++)
        {
            Assert.Equal(i + 749, first[i].LineId);
            Assert.Equal($"line {i + 749}", first[i].FullText);
        }
        Assert.Equal(first.Count, first.ToArray().Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => first[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => first[first.Count]);
    }

    private static LogRuleMatcher.CompiledHighlightRule[] Rules(int count) =>
        Enumerable.Range(0, count).Select(i => LogRuleMatcher.Compile(new HighlightRule
        {
            UseRegex = true, Enabled = true, Keyword = $"^missing{i} .*", Mode = LogRuleMatchMode.Terminal
        })).ToArray();

    [Fact]
    public void CompletedRxMatchesMultipleRegexRulesWithoutAllocatingAnotherLogPerRule()
    {
        var matcher = new StreamingHighlightRuleMatcher();
        var rules = Rules(12);
        var line = LogLine.Rx("missing11 value");
        for (int i = 0; i < 100; i++) matcher.Evaluate(line, rules, LogRuleMatchMode.Terminal);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            if (matcher.Evaluate(line, rules, LogRuleMatchMode.Terminal).Rule != rules[^1])
                throw new InvalidOperationException("Lost the last matching rule.");
        }
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 64 * 1024);
    }

    [Fact]
    public void MatchingWholeRowsAvoidsBuildingEmptyTerminalAndHexPrefixes()
    {
        var terminal = new TerminalFilterLineContext();
        var hex = new HexFilterLineContext();
        var line = LogLine.Rx("hot", [0x41, 0x42]);
        var rules = new object();
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= 1000; i++)
        {
            var a = terminal.Evaluate(line, i, i - 1, 1, rules, true, true, "", 1000, 10000);
            var b = hex.Evaluate(line, i, i - 1, 1, rules, true, true, null, 1000, 10000);
            if (!a.Visible || !b.Visible || a.Prefix.Length != 0 || b.Prefix.Length != 0)
                throw new InvalidOperationException("Unexpected prefix on a full record.");
        }
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 4096);
    }

    [Fact]
    public void ANewCopyOrTabSwitchCancelsPreparationWithoutReplacingTheNewOwner()
    {
        var session = new ClipboardCopySession();
        using var old = session.BeginPreparation();
        using var selection = session.TryBegin("new")!;
        Assert.True(old.Token.IsCancellationRequested);
        session.Complete(old);
        Assert.True(session.IsCurrent(selection));
        using var latest = session.BeginPreparation();
        Assert.True(selection.Token.IsCancellationRequested);
        session.Cancel();
        Assert.True(latest.Token.IsCancellationRequested);
        Assert.False(session.IsCurrent(latest));
    }

    [Fact]
    public void RepeatedHitsOnlyNotifyChangedStatisticsRows()
    {
        var stats = new EventStatistics();
        var view = new EventStatisticsViewModel(stats);
        var time = DateTimeOffset.UnixEpoch;
        var rules = Enumerable.Range(0, 100).Select(i => new EventRule { Name = $"rule {i}" }).ToArray();
        foreach (var rule in rules) stats.Record(rule, time, 0);
        view.Refresh();
        var unchanged = view.Rows[50];
        var changes = new List<NotifyCollectionChangedAction>();
        view.Rows.CollectionChanged += (_, e) => changes.Add(e.Action);
        stats.Record(rules[0], time.AddMilliseconds(10), 0);
        view.Refresh();
        Assert.Equal("2", view.Rows[0].Count);
        Assert.Same(unchanged, view.Rows[50]);
        Assert.Equal(NotifyCollectionChangedAction.Replace, Assert.Single(changes));
        stats.Record(rules[^1], time.AddMilliseconds(14), 0);
        view.Refresh();
        Assert.Equal(rules[^1].Name, view.Rows[0].RuleName);
        Assert.Equal(rules[0].Name, view.Rows[1].RuleName);
        Assert.Same(unchanged, view.Rows[51]);
    }

    [Fact]
    public async Task CopyingLargeHistoryDoesNotJoinStringsOnTheCallerThread()
    {
        var log = new LogViewModel(20_000);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        log.AddRange(Enumerable.Repeat(LogLine.Rx(new string('x', 100)), 20_000).ToArray());
        var token = TestContext.Current.CancellationToken;
        var start = GC.GetAllocatedBytesForCurrentThread();
        var copy = LogCopyText.PrepareAsync(log, null, token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(2_000_000 + 19_999 * Environment.NewLine.Length, (await copy)!.Text.Length);
        Assert.InRange(allocated, 0, 128 * 1024);
    }

    [Fact]
    public async Task BackgroundCopyFreezesTheRequestedHistoryBeforeClearOrRx()
    {
        var log = new LogViewModel(5000);
        log.SetShowTimestampInLogView(false);
        log.AddRange(new[] { LogLine.Tx("old"), LogLine.Mark("start"), LogLine.Tx("now"),
            LogLine.Rx("one"), LogLine.Rx("two", isPartialRxSegment: true) });
        var token = TestContext.Current.CancellationToken;
        var all = LogCopyText.PrepareAsync(log, null, token);
        var tx = LogCopyText.PrepareAsync(log, LogDirection.Tx, token);
        var marker = LogCopyText.PrepareAsync(log, LogDirection.Mark, token);
        log.AddRange(new[] { LogLine.Rx(" changed") });
        log.Clear();
        var tail = string.Join(Environment.NewLine, "TX > now", "RX < one", "RX < two");
        Assert.Equal(new LogCopyText(tail, 3), await tx);
        Assert.Equal(new LogCopyText("MARK > start" + Environment.NewLine + tail, 4), await marker);
        Assert.Equal(new LogCopyText("TX > old" + Environment.NewLine + "MARK > start" + Environment.NewLine + tail, 5), await all);
        Assert.Null(await LogCopyText.PrepareAsync(log, LogDirection.Tx, token));
        Assert.Null(await LogCopyText.PrepareAsync(log, LogDirection.Mark, token));
        Assert.Equal(new LogCopyText("", 0), await LogCopyText.PrepareAsync(log, null, token));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LogCopyText.PrepareAsync(log, null, canceled.Token));
    }

    [Fact]
    public void MeasureInteractionCostsWhenRequested()
    {
        var output = Environment.GetEnvironmentVariable("SERIAL_INTERACTION_METRICS");
        if (string.IsNullOrEmpty(output)) return;
        var results = new List<object>();
        void Measure(string name, Action action)
        {
            action();
            for (var run = 1; run <= 7; run++)
            {
                var start = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                action();
                var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                results.Add(new { name, run, bytes, ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds });
            }
        }
        var log = new LogViewModel(500_000);
        var batch = Enumerable.Repeat(LogLine.Rx("measuring 123"), 1000).ToArray();
        for (int i = 0; i < 500; i++) log.AddRange(batch);
        Measure("capture500k", () => GC.KeepAlive(log.GetVisibleSearchContentSnapshot()));
        var rules = Rules(12);
        var matcher = new StreamingHighlightRuleMatcher();
        var line = LogLine.Rx("missing11 value");
        Measure("regex10k", () =>
        {
            for (int i = 0; i < 10_000; i++) matcher.Evaluate(line, rules, LogRuleMatchMode.Terminal);
        });
        var stats = new EventStatistics();
        var view = new EventStatisticsViewModel(stats);
        var time = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < 1023; i++) stats.Record(new EventRule { Name = "old " + i }, time, 0);
        var hot = new EventRule { Name = "active" };
        Measure("statistics20", () =>
        {
            for (var i = 0; i < 20; i++)
            {
                stats.Record(hot, time = time.AddMilliseconds(1), 0);
                view.Refresh();
            }
        });
        File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(results));
    }
}

using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class RuleProcessingCostTests
{
    [Fact]
    public void DifferentHexLengthsShareOneSuffixPerConsumer()
    {
        var events = new StreamingEventRuleMatcher();
        var highlight = new StreamingHighlightRuleMatcher();
        const LogRuleMatchMode hex = LogRuleMatchMode.Hex;
        string[] patterns = ["AA BB CC DD", "BB CC DD", "CC DD"];
        var e = patterns.Select(p => LogRuleMatcher.Compile(new EventRule { Keyword = p, Mode = hex })).ToArray();
        var h = patterns.Select(p => LogRuleMatcher.Compile(new HighlightRule { Keyword = p, Mode = hex })).ToArray();
        var head = LogLine.Rx("", [0xAA, 0xBB, 0xCC], 1, true, contentMode: hex);
        events.BeginLine(head, e, hex);
        foreach (var rule in e) Assert.False(events.IsMatch(head, rule, hex, out _, out _));
        Assert.Null(highlight.Evaluate(head, h, hex).Rule);
        Assert.Equal(3, events.RetainedByteCount);
        Assert.Equal(3, highlight.RetainedByteCount);
        var last = LogLine.Rx("", [0xDD], 2, contentMode: hex);
        events.BeginLine(last, e, hex);
        foreach (var rule in e) Assert.True(events.IsMatch(last, rule, hex, out _, out _));
        Assert.Same(h[0], highlight.Evaluate(last, h, hex).Rule);
    }

    [Fact]
    public async Task CounterOnlyMatchesKeepLatestSummaryWithoutBuildingEventObjects()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        var rule = new EventRule { Name = "Alarm", Keyword = "WARN" };
        await detector.StartAsync(new[] { rule }, new(), token);
        var payload = PublishCounterSamples(detector);
        // Advance the channel enumerator beyond the matched line. This
        // measures the summary, independent of the reader's current item.
        Assert.True(detector.TryEnqueue(LogLine.System("idle")));
        await detector.StopAsync(token);
        Assert.Equal(1000, detector.Statistics.Total);
        Assert.Equal(1000, detector.DetectedEventCount);
        Assert.Contains("Alarm RX < WARN 001", detector.LastDetectedEventText);
        Assert.False(detector.DetectedEvents.TryRead(out _));
        Assert.False(detector.SequenceTriggerEvents.TryRead(out _));
        // Stop can resume inline on the last worker frame. Let it unwind
        // before testing whether the still-live detector roots the payload.
        for (var attempt = 0; attempt < 5 && payload.IsAlive; attempt++)
        {
            await Task.Delay(10, token);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(payload.IsAlive);
        Assert.Contains("Alarm RX < WARN 001", detector.LastDetectedEventText);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference PublishCounterSamples(EventDetector detector)
    {
        var line = LogLine.Rx("WARN 001", new byte[128]);
        for (int i = 0; i < 1000; i++) Assert.True(detector.TryEnqueue(line));
        return new WeakReference(line.RawBytes);
    }

    [Theory]
    [InlineData(true, false, 1024)]
    [InlineData(false, true, 600_000)]
    public void NonMatchesDoNotAllocateTextAndEvidenceForEveryRule(bool regex, bool fragments, int budget)
    {
        var rules = Enumerable.Range(1, 12).Select(n => LogRuleMatcher.Compile(
            new EventRule { Keyword = $"missing{n}", UseRegex = regex })).ToArray();
        var matcher = new StreamingEventRuleMatcher();
        var line = LogLine.Rx(new string('x', 128), isPartialRxSegment: fragments);
        void Evaluate()
        {
            matcher.BeginLine(line, rules, LogRuleMatchMode.Terminal);
            foreach (var rule in rules)
                if (matcher.IsMatch(line, rule, LogRuleMatchMode.Terminal, out _, out _))
                    throw new InvalidOperationException("Spurious event");
        }
        for (var i = 0; i < 200; i++) Evaluate();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) Evaluate();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, budget);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    public async Task RetainedRegexStateGrowsWithInputNotWithEveryEarlierPrefix(int count)
    {
        var log = new LogViewModel(4000);
        var rule = new HighlightRule { UseRegex = true, Keyword = "^x+Z$", ForegroundColor = "Red", UseAsViewFilter = true };
        log.SetHighlightRules(new[] { rule });
        var rows = Enumerable.Range(1, count).Select(i => LogLine.Rx(new string('x', 127) + (i == count ? 'Z' : 'x'),
            sequenceNumber: i, isPartialRxSegment: i != count)).ToArray();
        log.AddRange(rows);
        Assert.InRange(log.RetainedMemoryBytes, 0, 512 * 1024);
        await log.SetViewFiltersAsync(new[] { rule }, TestContext.Current.CancellationToken);
        if (count == 128)
            Assert.Equal(16384, Assert.Single(log.GetVisibleSearchContentSnapshot()).PayloadText.Length);
        else Assert.Empty(log.GetVisibleSearchContentSnapshot());
    }
}

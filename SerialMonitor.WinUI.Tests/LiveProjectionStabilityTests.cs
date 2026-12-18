using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class LiveProjectionStabilityTests
{
    [Fact]
    public void EmptyRegexRetriesHaveAnOverallDeadline()
    {
        Assert.True(RuleRegex.TryCreate("a+b|c?", false, out var rule, out _));
        Assert.False(rule!.IsMatch(new string('a', RuleRegex.MaxInputLength), out var error));
        Assert.NotNull(error);
        Assert.Empty(rule.Ranges("c"));
        Assert.True(RuleRegex.TryCreate("a+b|c?", false, out var reapplied, out _));
        Assert.True(reapplied!.IsMatch("c", out _));
        Assert.Empty(rule.Ranges("c"));
        Assert.True(RuleRegex.TryCreate("c?", false, out var normal, out _));
        Assert.True(normal!.IsMatch("abc", out _));
        Assert.Equal(2, Assert.Single(normal.Ranges("abc")).Start);
    }

    [Fact]
    public void SplitFilterAtCapacityDoesNotReplayAllHistoryOnEachNewFragment()
    {
        var log = new LogViewModel(1000);
        log.SetViewFilter(new() { Keyword = "OK", UseAsViewFilter = true });
        var rebuilds = 0;
        log.TextRebuilt += (_, _) => rebuilds++;
        for (int i = 0; i < 510; i++)
        {
            log.AddRange([LogLine.Rx($"part{i}", isPartialRxSegment: true)]);
            log.AddRange([LogLine.Rx("OK")]);
        }
        Assert.Equal(0, rebuilds);
        var lines = log.GetVisibleSearchContentSnapshot();
        Assert.Equal(500, lines.Count);
        Assert.Equal("part10OK", lines[0].PayloadText);
        Assert.Equal("part509OK", lines[^1].PayloadText);
        log.RefreshVisibleFormatting();
        Assert.Equal(lines, log.GetVisibleSearchContentSnapshot());
    }

    [Fact]
    public void LongLiteralsShareTheInputAcrossDifferentKeywordLengths()
    {
        var log = new LogViewModel(1000);
        log.SetHighlightRules(Enumerable.Range(1, 100).Select(i =>
            new HighlightRule { Keyword = new string('a', 3000 + i) + "b", ForegroundColor = "Red" }));
        log.AddRange([LogLine.Rx(new string('a', 4096), isPartialRxSegment: true)]);
        var batch = Enumerable.Range(0, 40).Select(_ => LogLine.Rx("aaaa", isPartialRxSegment: true)).ToArray();
        var before = GC.GetAllocatedBytesForCurrentThread();
        log.AddRange(batch);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4 * 1024 * 1024);
        log.AddRange([LogLine.Rx("b")]);
        Assert.Contains("\u001b[31m", log.GetVisibleTextSnapshot());
    }
}

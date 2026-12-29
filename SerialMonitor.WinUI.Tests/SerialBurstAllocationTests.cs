using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialBurstAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void LateColorAndCompletionOnSharedPageLeaveBothReadersUnchanged()
    {
        var log = new LogViewModel(1024);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        log.SetHighlightRules(new[] { new HighlightRule { Keyword = "FAULT", ForegroundColor = "Red" } });
        log.AddRange(Enumerable.Repeat(LogLine.Rx("ok"), 511).ToArray());
        log.AddRange(new[] { LogLine.Rx("FA", isPartialRxSegment: true) });
        var search = log.GetVisibleSearchContentSnapshot();
        var display = log.CaptureXtermSnapshot();
        log.AddRange(new[] { LogLine.Rx("ULT") });
        Assert.Contains("\x1b[31m", log.GetXtermTextSnapshot());
        Assert.Equal("FAULT", log.GetVisibleSearchContentSnapshot()[^1].FullText);
        log.AddRange(Enumerable.Repeat(LogLine.Rx("next"), 2048).ToArray());
        var text = string.Concat(display.Chunks(4096));
        Assert.EndsWith("FA", text);
        Assert.DoesNotContain("\x1b[31m", text);
        Assert.Equal("FA", search[^1].FullText);
    }

    [Fact]
    public void RollingHistoryReusesExpiredSlotsAndPreservesOldSearchAndDisplay()
    {
        var log = new LogViewModel(4096);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        var batch = Enumerable.Repeat(LogLine.Rx("new"), 256).ToArray();
        log.AddRange(Enumerable.Repeat(LogLine.Rx("old"), 4096).ToArray());
        var frozen = log.CaptureXtermSnapshot();
        var search = log.GetVisibleSearchContentSnapshot();
        // Evict all shared pages once. A subsequent complete turn can reuse the private storage.
        for (var i = 0; i < 32; i++) log.AddStream(batch, omitDelta: true);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++) log.AddStream(batch, omitDelta: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"16,384 projected records after rollover: {allocated} bytes.");
        Assert.Equal(4096, log.CurrentVisibleLineCount);
        Assert.Equal(24577, log.FirstRetainedVisibleLineId);
        Assert.Equal(string.Concat(Enumerable.Repeat("new\r\n", 4096)), log.GetVisibleTextSnapshot());
        Assert.Equal(4096, search.Count);
        Assert.All(search, line => Assert.Equal("old", line.FullText));
        var snapshot = string.Concat(frozen.Chunks(4096));
        Assert.Equal(4096, snapshot.Split("old\r\n").Length - 1);
        Assert.DoesNotContain("new", snapshot);
        Assert.InRange(allocated, 0, 256 * 1024);
    }

    [Fact]
    public async Task SparseEventsKeepAllMatchesAcrossRecordsAndRuleChanges()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        var rules = new[] {
            new EventRule { Name = "A", Keyword = "ALARM", TrayNotificationEnabled = true },
            new EventRule { Name = "B", Keyword = "ARM", TrayNotificationEnabled = true }
        };
        await detector.StartAsync(rules, new EventContextSettings(), token);
        var ordinary = LogLine.Rx("normal");
        var before = GC.GetTotalAllocatedBytes(true);
        for (var i = 0; i < 65536; i++)
            if (!detector.TryEnqueue(ordinary)) Assert.Fail("Ordinary RX rejected.");
        Assert.True(detector.TryEnqueue(LogLine.Rx("AL", isPartialRxSegment: true)));
        Assert.True(detector.TryEnqueue(LogLine.Rx("ARM")));
        async Task<string> Next() =>
            (await detector.DetectedEvents.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token)).RuleName;
        Assert.Equal("A", await Next());
        Assert.Equal("B", await Next());
        detector.UpdateRules(new[] { rules[1] });
        Assert.True(detector.TryEnqueue(LogLine.Rx("ALARM")));
        Assert.Equal("B", await Next());
        await detector.StopAsync(token);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.Equal(3, detector.DetectedEventCount);
        Assert.Equal(0, detector.DroppedInputLineCount);
        Assert.Equal(0, detector.ErrorCount);
        output.WriteLine($"65,536 nonmatches and three matches: {allocated} bytes.");
        // Process-wide counts are meaningful only during the isolated performance run.
        if (Environment.GetEnvironmentVariable("SERIAL_LOG_PERF") == "1")
            Assert.InRange(allocated, 0, 6 * 1024 * 1024);
    }
}

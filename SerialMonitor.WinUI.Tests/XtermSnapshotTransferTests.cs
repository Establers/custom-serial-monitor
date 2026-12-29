using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermSnapshotTransferTests(ITestOutputHelper output)
{
    [Fact]
    public void FullRestoreSharesHistoryButFreezesLiveColorAndPartialChanges()
    {
        var log = new LogViewModel(100_000);
        log.SetHighlightRules(new[] { new HighlightRule { Keyword = "FAULT", ForegroundColor = "Red" } });
        var rows = Enumerable.Repeat(LogLine.Rx("sample"), 1000).ToArray();
        for (var i = 0; i < 100; i++) log.AddRange(rows);
        log.AddRange(new[] { LogLine.Rx("FA", isPartialRxSegment: true), LogLine.Tx("echo"),
            LogLine.Rx("UL", isPartialRxSegment: true) });
        var text = log.GetXtermTextSnapshot();
        _ = log.CaptureXtermSnapshot();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = log.CaptureXtermSnapshot();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Restore snapshot, {log.CurrentVisibleLineCount} rows: {allocated} bytes.");
        log.AddRange(new[] { LogLine.Rx("T") });
        Assert.Contains("\x1b[31m", log.GetXtermTextSnapshot());
        log.AddRange(rows);
        log.SetCapacity(100);
        log.Clear();
        Assert.Equal(text.Length, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(text, string.Concat(snapshot.Chunks(4096)));
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Fact]
    public void OneOpenRxDoesNotForceCopyingEverySubsequentTransmitPage()
    {
        var log = new LogViewModel(50000);
        log.AddRange(new[] { LogLine.Rx("partial", isPartialRxSegment: true) });
        var tx = Enumerable.Repeat(LogLine.Tx("sent"), 1000).ToArray();
        for (int i = 0; i < 40; i++) log.AddRange(tx);
        var expected = log.GetXtermTextSnapshot();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = log.CaptureXtermSnapshot();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        log.AddRange(new[] { LogLine.Rx("later") });
        log.Clear();
        Assert.Equal(expected, string.Concat(snapshot.Chunks(65536)));
        Assert.InRange(allocated, 0, 64 * 1024);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => snapshot.Measure(canceled.Token));
    }

    [Fact]
    public void SnapshotTransferReusesOneBufferAcrossPagesAndTransportBoundaries()
    {
        var model = new LogViewModel(5000);
        model.AddRange(Enumerable.Range(0, 5000)
            .Select(i => LogLine.Rx($"한글 😀 sample {i:D6} " + new string('x', 60))).ToArray());
        var expected = model.GetXtermTextSnapshot();
        using var buffer = new XtermRestoreBuffer(256 * 1024);
        int Transfer()
        {
            var snapshot = model.CaptureXtermSnapshot();
            var length = 0;
            foreach (var count in snapshot.WriteChunks(buffer))
            {
                if (!expected.AsSpan(length, count).SequenceEqual(buffer.Characters[..count]))
                    throw new InvalidOperationException("Snapshot changed");
                length += count;
            }
            return length;
        }
        Assert.Equal(expected.Length, Transfer());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Transfer();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected.Length, actual);
        Assert.InRange(allocated, 0, 256 * 1024);
    }

    [Fact]
    public void EmptyStartupSnapshotStillHasOneCommitBoundary()
    {
        // ReplaceXtermLogAsync commits each yielded chunk. Returning no chunks
        // left the WebView navigation state busy even after live RX arrived.
        var snapshot = new LogViewModel(100).CaptureXtermSnapshot();
        Assert.Equal(0, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(string.Empty, Assert.Single(snapshot.Chunks(256 * 1024)));
    }

    [Fact]
    public void NonemptySnapshotsKeepTheirBoundedStreamingBoundaries()
    {
        var model = new LogViewModel(100);
        model.AddRange([LogLine.Rx(new string('x', 256 * 1024 + 40))]);
        var text = model.GetXtermTextSnapshot();
        var snapshot = model.CaptureXtermSnapshot();
        model.Clear();
        var chunks = snapshot.Chunks(256 * 1024).ToArray();

        Assert.Equal(text.Length, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(2, chunks.Length);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, 256 * 1024));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void FrozenRowsPreserveUnicodeAndPartialEndingsWhileLiveRxAdvances()
    {
        var model = new LogViewModel(100);
        model.AddRange([LogLine.Tx("hello"), LogLine.Rx(string.Concat(Enumerable.Repeat("🙂한", 200)),
            isPartialRxSegment: true, timestamp: DateTimeOffset.UnixEpoch.AddDays(-1))]);
        var text = model.GetXtermTextSnapshot();
        var frozen = model.CaptureXtermSnapshot();
        model.AddRange([LogLine.Rx("later")]);
        Assert.Equal(text.Length, frozen.Measure(TestContext.Current.CancellationToken));
        foreach (var limit in new[] { 64, 65, 66, 256 })
        {
            var chunks = frozen.Chunks(limit).ToArray();
            Assert.All(chunks, chunk =>
            {
                Assert.InRange(chunk.Length, 1, limit);
                Assert.False(char.IsHighSurrogate(chunk[^1]));
                Assert.False(char.IsLowSurrogate(chunk[0]));
            });
            Assert.Equal(text, string.Concat(chunks));
        }
    }
}

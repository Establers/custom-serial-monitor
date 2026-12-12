using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermSnapshotTransferTests
{
    [Fact]
    public void EmptyStartupSnapshotStillHasOneCommitBoundary()
    {
        // ReplaceXtermLogAsync commits each yielded chunk. Returning no chunks
        // left the WebView navigation state busy even after live RX arrived.
        var snapshot = new LogViewModel(100).CaptureXtermSnapshot();
        Assert.Equal(0, snapshot.Measure());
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

        Assert.Equal(text.Length, snapshot.Measure());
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
        Assert.Equal(text.Length, frozen.Measure());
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

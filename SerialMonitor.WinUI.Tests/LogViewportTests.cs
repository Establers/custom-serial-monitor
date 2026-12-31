using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.Services.LogAnalysis;

namespace SerialMonitor.WinUI.Tests;

public sealed class LogViewportTests
{
    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 20)]
    [InlineData(27, 27)]
    [InlineData(28, 27)]
    [InlineData(129, 25)]
    [InlineData(100_000_017, 28)]
    [InlineData(4_500_000_003, 220)]
    public void LogicalRangeHasNoBlankTailOrPixelSizedExtent(long total, int visible)
    {
        var view = new LogViewport(total, visible);
        Assert.Equal(0, view.FromThumb(-12));
        Assert.Equal(view.Maximum, view.FromThumb(double.PositiveInfinity));
        Assert.Equal(view.Maximum, view.FromThumb(view.Maximum));
        Assert.Equal(total, view.Maximum + view.Length(view.Maximum));
        foreach (long rank in new[] { 0, 127, 128, total / 2, total - 1 })
        {
            long top = view.Anchor(rank);
            var window = view.Window(top);
            Assert.InRange(window.Start, 0, top);
            Assert.InRange(window.Length, 0, visible + LogViewport.InitialRead);
            Assert.True(window.Start + window.Length <= total);
            Assert.True(view.Covers(top, window.Start, window.Length));
            Assert.False(view.NearEdge(top, window.Start, window.Length));
            if (rank >= 0 && rank < total)
                Assert.InRange(rank, top, top + view.Length(top) - 1);
        }
    }

    [Fact]
    public void GrowingAtTheTailClampsTheRestoredOffsetBeforeTheNextRead()
    {
        var before = new LogViewport(1000, 10);
        var after = new LogViewport(1000, 20);
        var first = after.Clamp(before.Maximum);
        var window = after.Window(first);
        Assert.Equal(980, first);
        Assert.Equal(1000, window.Start + window.Length);
        Assert.True(after.Covers(first, window.Start, window.Length));
        Assert.False(after.NearEdge(first, window.Start, window.Length));
    }

    [Fact]
    public void WheelMovementAndReversalsPreserveEveryRankWhileRefreshingTheCache()
    {
        var view = new LogViewport(32771, 31);
        var window = view.Window(0);
        int reads = 1;
        foreach (var position in Enumerable.Range(0, (int)view.Maximum + 1)
            .Concat(Enumerable.Range(0, (int)view.Maximum + 1).Reverse()))
        {
            if (view.NearEdge(position, window.Start, window.Length))
            {
                window = view.Window(position);
                reads++;
            }
            Assert.True(view.Covers(position, window.Start, window.Length));
            Assert.Equal(position, view.Reveal(position, position));
            Assert.Equal(position, view.Reveal(position, position + view.Visible - 1));
        }
        Assert.True(reads < 2500);
        Assert.Equal(1, view.Reveal(0, 31));
        Assert.Equal(126, view.Reveal(127, 126));
    }

    [Fact]
    public void ScrollOverFilteredIdsDoesNotChangeOrSkipCrossBoundaryMatches()
    {
        using var hits = new MatchedRows();
        for (long i = 0; i < 50_000; ++i) hits.Add(7 + i * 13);
        hits.Finish();
        var view = new LogViewport(hits.Count, 33);
        foreach (var top in new long[] { 0, 112, 125, 128, 130, 32_768, view.Maximum, 4095, 0 })
        {
            var (first, length) = view.Window(top);
            var ids = hits.Page(first, length);
            for (int i = 0; i < view.Visible; ++i)
                Assert.Equal(7 + (top + i) * 13, ids[top + i - first]);
        }
    }

    [Fact]
    public async Task ExportedLongHexSuggestsHexEvenWhenPreviewEndsInHalfAByte()
    {
        var folder = Directory.CreateTempSubdirectory("LogViewport-");
        try
        {
            var path = Path.Combine(folder.FullName, "full.log");
            byte[] bytes = new byte[65_536];
            bytes[^2] = 0xAB;
            bytes[^1] = 0xCD;
            var segment = LogLine.HexSegment("decoded", bytes, 1, DateTimeOffset.Now);
            var token = TestContext.Current.CancellationToken;
            await new LogHistoryExporter().ExportAsync(path, new[] { segment, LogLine.RxPartialTerminator() }, token);
            var files = SavedLogSource.Inspect(new[] { path }, token);
            Assert.True(files[0].SuggestRxHex);
            using var run = new SavedLogAnalysis(new(files, new(true, false)));
            run.Build([new LogRule { Mode = LogRuleMatchMode.Hex, UseForEvent = true, Keyword = "AB CD" }],
                null, _ => { }, token);
            using var cursor = run.Source.OpenCursor(token);
            Assert.Equal(bytes, cursor.Read(1).Line!.RawBytes);
            Assert.Equal(1, run.Rules.Events);
            Assert.Equal(0, run.Excluded);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("RX < ", 1)]
    [InlineData("TX > ", 1)]
    [InlineData("TX > ", 0)]
    public void InconclusiveLastSampleDoesNotOverrideCompleteHexRecords(string direction, int trailingDigits)
    {
        var folder = Directory.CreateTempSubdirectory("ClippedHex-");
        try
        {
            const string stamp = "[2026-12-01 12:23:45.678] ";
            var prefix = stamp + direction;
            var payload = prefix + "01 03 04\r\n" + stamp + "MARK > ";
            int fill = SavedLog.Chunk - payload.Length - 2 - prefix.Length - trailingDigits;
            string path = Path.Combine(folder.FullName, "capture.log");
            File.WriteAllText(path, payload + new string('M', fill) + "\r\n" + prefix + "AB CD\r\n");
            var file = Assert.Single(SavedLogSource.Inspect(new[] { path }, TestContext.Current.CancellationToken));
            Assert.True(direction.StartsWith("RX", StringComparison.Ordinal) ? file.SuggestRxHex : file.SuggestTxHex);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("AB CD E", true)]
    [InlineData("AB CD ", true)]
    [InlineData("AB CD Z", false)]
    [InlineData("AB CD  ", false)]
    [InlineData("AB;CD", false)]
    public void PartialPreviewNeverRelaxesActualHexDecoding(string text, bool suggested)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        Assert.Equal(suggested, SavedRecord.IsHexSample(bytes, true));
        Assert.False(SavedRecord.IsHexSample(bytes, false));
        Assert.False(SavedRecord.TryHex(bytes, out _));
    }
}

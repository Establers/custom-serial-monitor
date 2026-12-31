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
    public void PendingSeekWinsOverAnOldVisibleSelectionDuringResize()
    {
        var viewport = new LogViewport(5000, 30);
        Assert.Equal(3300, viewport.Resize(100, 3300, 108, -1, 22));
        Assert.Equal(4970, viewport.Resize(100, 4978, 108, 4999, 22));
        Assert.Equal(4970, viewport.Resize(4978, 4978, 4999, -1, 22));
        Assert.Equal(145, viewport.Resize(100, 100, 174, -1, 80));
    }

    [Fact]
    public void FinishedReadMustAdvanceTowardLatestTargetOrBeDiscarded()
    {
        var viewport = new LogViewport(5000, 20);
        Assert.Equal(1000, viewport.Presentation(0, 4000, 1000, 1000, 20));
        Assert.Equal(4000, viewport.Presentation(4900, 1000, 4000, 4000, 20));
        Assert.Null(viewport.Presentation(0, 100, 2000, 2000, 20));
        Assert.Null(viewport.Presentation(0, 0, 100, 100, 20));
        Assert.Equal(490, viewport.Presentation(0, 490, 500, 450, 128));
        Assert.Null(viewport.Presentation(0, 4970, 4999, 4999, 1));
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
            Assert.Equal(2, run.Source.Rows);
            if (files[0].ChangeTime != 0) Assert.True(run.Source.IndexBytes >= WidePreviews.BlockSize);
            Assert.Equal(514, cursor.Preview(1, scrolling: true).Body.Length);
            Assert.Empty(cursor.Preview(2, scrolling: true).Body);
            Assert.Equal(bytes, cursor.Read(1).Line!.RawBytes);
            Assert.Equal(1, run.Rules.Events);
            Assert.Equal(0, run.Excluded);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void WideHexScrollingHasBoundedAllocationsAndChecksTheInvisibleTail()
    {
        var folder = Directory.CreateTempSubdirectory("WideScroll-");
        try
        {
            const string stamp = "[2026-12-01 12:23:45.678] RX < ";
            string body = string.Concat(Enumerable.Repeat("55 ", 65534)) + "AB CD";
            string path = Path.Combine(folder.FullName, "capture.log");
            File.WriteAllLines(path, Enumerable.Repeat(stamp + body, 128));
            var token = TestContext.Current.CancellationToken;
            var files = SavedLogSource.Inspect(new[] { path }, token);
            using var run = new SavedLogAnalysis(new(files, new(true, false)));
            run.Build([new() { Keyword = "AB CD", UseForEvent = true, Mode = LogRuleMatchMode.Hex }], null, _ => { }, token);
            Assert.Equal(128, run.Rules.Events);
            using (var warm = run.Source.OpenCursor(token)) _ = warm.Preview(1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            using (var cursor = run.Source.OpenCursor(token))
            {
                for (int i = 1; i <= 128; i++)
                {
                    var preview = cursor.Preview(i);
                    if (preview.Number != i || preview.Issue != RecordIssue.None || preview.Body.Length != 514)
                        throw new InvalidDataException($"Wrong projection at {i}.");
                }
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(allocated, 0, 2 * 1024 * 1024);
            using (var cursor = run.Source.OpenCursor(token))
                Assert.Equal(body, cursor.Read(128).Body);
            using (var edit = File.OpenWrite(path))
            {
                edit.Position = edit.Length - 3;
                edit.WriteByte((byte)'F');
            }
            using var after = run.Source.OpenCursor(token);
            Assert.Throws<IOException>(() => after.Preview(128));
            File.SetLastWriteTimeUtc(path, files[0].LastWriteUtc.AddMinutes(1));
            Assert.Throws<IOException>(() => after.Preview(128, scrolling: true));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void WidePreviewIndexChecksRowIdentityAndReleasesItsTemporaryFile()
    {
        var folder = Directory.CreateTempSubdirectory("WideIndex-");
        try
        {
            byte[] prefix = new byte[WidePreviews.BlockSize], actual = new byte[prefix.Length];
            Array.Fill(prefix, (byte)'A');
            prefix[SavedRecord.PreviewBytes] = (byte)10;
            prefix[^1] = (byte)10;
            using (var previews = new WidePreviews(new(folder.FullName)))
            {
                for (int i = 1; i <= 513; i++)
                {
                    prefix[1] = (byte)(i % 5);
                    Assert.Equal(i, previews.Add(10L * i, prefix));
                }
                Assert.Single(folder.GetFiles("*.idx"));
                previews.Read(2, 20, actual);
                Assert.Equal(2, actual[1]);
                Assert.Equal(prefix[2..], actual[2..]);
                Assert.Throws<IOException>(() => previews.Read(2, 30, actual));
                previews.Read(513, 5130, actual);
                Assert.Equal(prefix, actual);
            }
            Assert.Empty(folder.GetFiles());
            using var limited = new WidePreviews(new(folder.FullName, () => AnalysisStorage.ReserveBytes));
            for (int i = 1; i <= 512; i++) Assert.Equal(i, limited.Add(i, prefix));
            Assert.Equal(0, limited.Add(513, prefix));
            limited.Read(512, 512, actual);
            Assert.Equal(prefix, actual);
            Assert.Empty(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void ScrollingNeverTruncatesADetailReadOrExportOnTheSameCursor()
    {
        var folder = Directory.CreateTempSubdirectory("WideDetail-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var path = Path.Combine(folder.FullName, "wide.log");
            var body = new string('가', 511) + "😊" + new string('나', 50_000);
            var line = "[2026-12-01 12:23:45.678] EXT RX < " + body + "\r\n";
            File.WriteAllText(path, line + line, System.Text.Encoding.UTF8);
            using var log = new SavedLog(SavedLogSource.Inspect(new[] { path }, token), new(false, false));
            log.Build(_ => { }, _ => { }, token);
            using var cursor = log.OpenCursor(token);
            var first = cursor.Preview(1, scrolling: true);
            Assert.Equal(cursor.Preview(1), first);
            Assert.Equal("EXT RX <", first.Direction);
            Assert.Equal(new string('가', 511) + " …", first.Body);
            Assert.Equal(first.Body, cursor.Preview(2, scrolling: true).Body);
            Assert.Equal(line, System.Text.Encoding.UTF8.GetString(cursor.ExportRow(2).Span));
            Assert.Equal(first, cursor.Preview(1, scrolling: true));
            Assert.Equal(body, cursor.Read(1).Body);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservingFileTimeCannotSubstituteUnverifiedBytesForDisplayOrExport(bool changePrefix)
    {
        var folder = Directory.CreateTempSubdirectory("ScrollIntegrity-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var path = Path.Combine(folder.FullName, "wide.log");
            var header = "[2026-12-01 12:23:45.678] RX < ";
            var line = header + new string('A', 150_000) + "\r\n";
            File.WriteAllText(path, line + line);
            var files = SavedLogSource.Inspect(new[] { path }, token);
            using var log = new SavedLog(files, new(false, false));
            log.Build(_ => { }, _ => { }, token);
            using var cursor = log.OpenCursor(token);
            Assert.Equal(150_000, cursor.Read(1).Body.Length);
            _ = cursor.Preview(2, scrolling: true);
            using (var edit = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                edit.Position = changePrefix ? header.Length : line.Length - 3;
                edit.WriteByte((byte)'B');
            }
            File.SetLastWriteTimeUtc(path, files[0].LastWriteUtc);
            Assert.Throws<IOException>(() => cursor.Preview(1, scrolling: true));
            Assert.Throws<IOException>(() => cursor.Read(1));
            Assert.Throws<IOException>(() => cursor.ExportRow(1));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void PreviewAndDecodeAgreeOnBadBytesOutsideTheVisiblePrefix()
    {
        var folder = Directory.CreateTempSubdirectory("ScrollIssues-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var path = Path.Combine(folder.FullName, "issues.log");
            const string stamp = "[2026-12-01 12:23:45.678] ";
            string heading = stamp + "RX < " + string.Concat(Enumerable.Repeat("01 ", 1000));
            File.WriteAllLines(path, new[] { heading + "0G", heading + "FF", stamp + "TX > 01",
                stamp + "EXT RX < 02", stamp + "MARK > " + new string('가', 511) + "😊", stamp + "SYS done" });
            using (var stream = new FileStream(path, FileMode.Append))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(heading));
                stream.Write([0xff, 13, 10]);
            }
            var files = SavedLogSource.Inspect(new[] { path }, token);
            using var run = new SavedLogAnalysis(new(files, new(true, true)));
            run.Build([], null, _ => { }, token);
            using var cursor = run.Source.OpenCursor(token);
            for (long row = 1; row <= run.Source.Rows; row++)
            {
                var preview = cursor.Preview(row);
                var record = cursor.Read(row);
                Assert.Equal(record.Issue, preview.Issue);
                Assert.Equal(record.Line?.DirectionText ?? "—", preview.Direction);
                Assert.Equal(record.Line?.Timestamp, preview.At);
                Assert.DoesNotContain('\uFFFD', preview.Body);
            }
            Assert.Equal(RecordIssue.InvalidHex, cursor.Preview(1).Issue);
            Assert.Equal(RecordIssue.Invalid, cursor.Preview(7).Issue);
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

using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class HexSelectionTests
{
    private static LogViewModel HexLog(LogViewMemoryPolicy? policy = null)
    {
        var log = new LogViewModel(1500, policy ?? LogViewMemoryPolicy.Default);
        log.SetRxDisplayMode(RxDisplayMode.Hex);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        return log;
    }

    [Fact]
    public void RepeatedInspectionDoesNotAllocatePerLookupOrCaptureTheHistory()
    {
        var log = HexLog();
        log.SetCapacity(100_000);
        var batch = Enumerable.Range(0, 1000).Select(_ => LogLine.Rx("", [0xFF, 0])).ToArray();
        for (int i = 0; i < 100; i++) log.AddRange(batch);
        var rows = log.GetVisibleSearchContentSnapshot();
        var id = rows[^1].LineId;
        Assert.True(log.MatchesHexSelection(id, 0, "FF 00"));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = 0;
        for (int i = 0; i < 10_000; i++)
            if (log.MatchesHexSelection(id, 0, "FF 00")) found++;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"10,000 HEX lookups allocated {allocated} bytes");
        Assert.Equal(10_000, found);
        Assert.True(allocated < 4096, $"Allocated {allocated} bytes during 10,000 lookups");
    }

    [Fact]
    public void OnlyHexTxAndRxFromBytesMatchEvenWhenTextLooksIdentical()
    {
        var log = HexLog();
        log.AddRange((LogLine[])[
            LogLine.Tx("41 42", [0x41, 0x42], contentMode: LogRuleMatchMode.Hex),
            LogLine.Tx("41 42", "41 42"u8.ToArray()),
            LogLine.System("41 42"),
            LogLine.Mark("41 42"),
            LogLine.Rx("AB", [0x41, 0x42]),
            LogLine.Rx("AB", [0x41, 0x42]).OnStream(2, external: true),
            LogLine.Rx("41 42")
        ]);

        var rows = log.GetVisibleSearchContentSnapshot();
        var hexId = rows[0].LineId;
        Assert.True(log.MatchesHexSelection(hexId, 0, "41 42"));
        Assert.False(log.MatchesHexSelection(rows[1].LineId, 0, "41 42"));
        Assert.False(log.MatchesHexSelection(rows[2].LineId, rows[2].PayloadStart, "41 42"));
        Assert.False(log.MatchesHexSelection(rows[3].LineId, rows[3].PayloadStart, "41 42"));
        Assert.True(log.MatchesHexSelection(rows[4].LineId, 0, "41 42"));
        Assert.True(log.MatchesHexSelection(rows[5].LineId, rows[5].PayloadStart, "41 42"));
        Assert.False(log.MatchesHexSelection(rows[6].LineId, 0, "41 42"));

        log.SetRxDisplayMode(RxDisplayMode.Terminal);
        Assert.False(log.MatchesHexSelection(hexId, 0, "41 42"));
        log.SetRxDisplayMode(RxDisplayMode.Hex);
        Assert.True(log.MatchesHexSelection(hexId, 0, "41 42"));
        Assert.False(log.MatchesHexSelection(rows[1].LineId, 0, "41 42"));
    }

    [Fact]
    public void AcceptsOnlyOneToEightCompleteAlignedBytesFromPayload()
    {
        var log = new LogViewModel(10);
        log.SetRxDisplayMode(RxDisplayMode.Hex);
        log.AddRange((LogLine[])[new LogLine(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
            LogDirection.Rx, "", [0xFF, 0, 1, 2, 3, 4, 5, 6, 7])]);
        var row = Assert.Single(log.GetVisibleSearchContentSnapshot());
        var start = row.PayloadStart;
        Assert.True(log.MatchesHexSelection(row.LineId, start + 3, "00 01 02 03 04 05 06 07"));
        Assert.True(log.MatchesHexSelection(row.LineId, start + 24, "07"));
        Assert.False(log.MatchesHexSelection(row.LineId, 1, "20"));
        Assert.False(log.MatchesHexSelection(row.LineId, -1, "FF"));
        Assert.False(log.MatchesHexSelection(row.LineId, int.MaxValue, "FF"));
        Assert.False(log.MatchesHexSelection(row.LineId, start + 1, "F 00"));
        Assert.False(log.MatchesHexSelection(row.LineId, start, "FF 0"));
        Assert.False(log.MatchesHexSelection(row.LineId, start, ""));
        Assert.False(log.MatchesHexSelection(row.LineId, start, "ff 00"));
        Assert.False(log.MatchesHexSelection(row.LineId, start, "FF 00 01 02 03 04 05 06 07"));
        Assert.False(log.MatchesHexSelection(row.LineId, start + 24, "07 08"));
    }

    [Fact]
    public void FiltersAndEvictionInvalidateOldIdsAcrossPages()
    {
        var log = HexLog();
        log.AddRange(Enumerable.Range(0, 1300)
            .Select(i => LogLine.Rx("", [i % 2 == 0 ? (byte)0xAA : (byte)0xBB])).ToArray());
        var rows = log.GetVisibleSearchContentSnapshot();
        log.SetViewFilter(new HighlightRule { Keyword = "AA", Mode = LogRuleMatchMode.Hex });
        Assert.True(log.MatchesHexSelection(rows[1024].LineId, 0, "AA"));
        Assert.False(log.MatchesHexSelection(rows[1025].LineId, 0, "BB"));
        log.SetViewFilter(null);
        Assert.True(log.MatchesHexSelection(rows[1025].LineId, 0, "BB"));
        log.SetCapacity(720);
        Assert.False(log.MatchesHexSelection(rows[579].LineId, 0, "BB"));
        Assert.True(log.MatchesHexSelection(rows[580].LineId, 0, "AA"));
        Assert.True(log.MatchesHexSelection(rows[^1].LineId, 0, "BB"));
        log.Clear();
        Assert.False(log.MatchesHexSelection(rows[^1].LineId, 0, "BB"));
    }

    [Fact]
    public void LookupDoesNotFlushPendingRxOrResolveBeyondPublishedText()
    {
        var log = HexLog();
        log.AddRange((LogLine[])[LogLine.Rx("A", [0x41], isPartialRxSegment: true)]);
        var id = Assert.Single(log.GetVisibleSearchContentSnapshot()).LineId;
        log.AddRange((LogLine[])[LogLine.Rx("B", [0x42], isPartialRxSegment: true)]);
        Assert.True(log.MatchesHexSelection(id, 0, "41"));
        Assert.False(log.MatchesHexSelection(id, 3, "42"));
        Assert.False(log.MatchesHexSelection(id, 0, "41 42"));
        Assert.True(log.PartialRxVisualLineActive);
        log.AddRange((LogLine[])[LogLine.RxPartialTerminator()]);
        Assert.True(log.MatchesHexSelection(id, 0, "41 42"));
    }

    [Fact]
    public void APreviewCannotBeInspectedEvenBeforeTheEllipsis()
    {
        var log = HexLog(new LogViewMemoryPolicy(HexPreviewBytes: 2, PreviewCharacters: 5));
        log.AddRange((LogLine[])[
            LogLine.Rx("ABC", [0x41, 0x42, 0x43]),
            LogLine.Tx("41 42 43", [0x41, 0x42, 0x43], contentMode: LogRuleMatchMode.Hex),
            LogLine.Rx("", [0x41], isPartialRxSegment: true),
            LogLine.Rx("", [0x42, 0x43, 0x44], isPartialRxSegment: true)
        ]);
        var rows = log.GetVisibleSearchContentSnapshot();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.False(log.MatchesHexSelection(row.LineId, 0, "41")));
    }
}

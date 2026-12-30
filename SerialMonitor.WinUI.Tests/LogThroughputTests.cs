using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class LogThroughputTests
{
    [Fact]
    public void RebuildingHiddenCompleteLinesAvoidsPerRecordHeaderCopies()
    {
        var log = new LogViewModel(32768);
        log.SetViewFilter(new HighlightRule { Keyword = "absent", UseAsViewFilter = true });
        log.AddRange(Enumerable.Repeat(LogLine.Rx("short"), 32768).ToArray());
        log.RefreshVisibleFormatting();
        var before = GC.GetAllocatedBytesForCurrentThread();
        log.RefreshVisibleFormatting();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, log.CurrentVisibleLineCount);
        Assert.Equal(32768, log.TotalRetainedLineCount);
        Assert.InRange(bytes, 0, 768 * 1024);
    }

    [Fact]
    public void ConsecutiveRowsKeepTheirRuleIdentityAcrossMixedPagesAndRollover()
    {
        var log = new LogViewModel(2048);
        var red = new HighlightRule { Keyword = "hot", ForegroundColor = "Red" };
        log.SetHighlightRules(new[] { red });
        log.AddRange(Enumerable.Range(1, 1300).Select(i => LogLine.Rx($"hot {i}", sequenceNumber: i)).ToArray());
        log.SetHighlightRules(Array.Empty<HighlightRule>());
        var tail = LogLine.Rx("tail", sequenceNumber: 1304);
        log.AddRange(new[] { LogLine.Tx("TX"), LogLine.Rx("hot ", sequenceNumber: 1303, isPartialRxSegment: true), tail });
        log.AddRange(Enumerable.Range(0, 1200).Select(i => LogLine.Rx($"cold {i}")).ToArray());
        var expected = log.GetXtermTextSnapshot();
        log.RefreshVisibleFormatting();
        Assert.Equal(expected, log.GetXtermTextSnapshot());
        Assert.True(log.TryGetSearchLine(tail, out var found));
        Assert.Equal(1302, found.LineId);
        Assert.Equal("hot tail", found.PayloadText);
        Assert.Equal(2048, log.TotalRetainedLineCount);
        Assert.Equal("hot 456", log.GetRetainedLinesSnapshot()[0].Text);
    }

    [Fact]
    public void ReformatDoesNotBuildAndDiscardATerminalCopyOfEachRow()
    {
        var log = new LogViewModel(1024);
        var body = new string('x', 1024);
        log.AddRange(Enumerable.Range(0, 1024).Select(i => LogLine.Rx(body, sequenceNumber: i)).ToArray());
        var expected = log.GetXtermTextSnapshot();
        log.RefreshVisibleFormatting();
        var before = GC.GetAllocatedBytesForCurrentThread();
        log.RefreshVisibleFormatting();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected, log.GetXtermTextSnapshot());
        // 2 MiB of payload plus line metadata, without a second tagged copy.
        Assert.InRange(bytes, 0, 3 * 1024 * 1024);
    }

    [Fact]
    public void GrowingHistoryDoesNotRecopyAllRetainedRuleContexts()
    {
        var log = new LogViewModel(20_000);
        var first = LogLine.Rx("first");
        log.AddRange(Enumerable.Repeat(first, 16_384).ToArray());
        var last = LogLine.Rx("last");
        var before = GC.GetAllocatedBytesForCurrentThread();
        log.AddRange(new[] { last });
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var retained = log.GetRetainedLinesSnapshot();
        Assert.Equal(16_385, retained.Count);
        Assert.Same(first, retained[0]);
        Assert.Same(last, retained[^1]);
        Assert.InRange(bytes, 0, 768 * 1024);
    }

    [Theory]
    [InlineData(RxEncodingMode.Utf8)]
    [InlineData(RxEncodingMode.Cp949)]
    public void RepeatedLargeFramesAllocateMostlyTheDecodedStringAndRecoverAfterInvalidInput(RxEncodingMode mode)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var decoder = new StreamingEncodingDecoder(mode);
        var input = Encoding.ASCII.GetBytes(new string('x', 32768));
        _ = decoder.Decode(input, true);
        Assert.True(decoder.Decode([0xEA], true).HadError);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = default(DecodeResult);
        for (var i = 0; i < 8; i++) decoded = decoder.Decode(input, true);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(decoded.HadError);
        Assert.Equal(new string('x', input.Length), decoded.Text);
        Assert.InRange(bytes, 0, input.Length * 3 * 8);
    }

    [Fact]
    public void ExportAndEventJumpFollowPartialLineAcrossHistoryPagesAfterEviction()
    {
        var log = new LogViewModel(1024);
        var rows = Enumerable.Range(1, 1100).Select(i => LogLine.Rx($"row {i}", sequenceNumber: i)).ToArray();
        rows[511] = LogLine.Rx("split", sequenceNumber: 512, isPartialRxSegment: true);
        rows[512] = LogLine.Rx("-line", sequenceNumber: 513, isPartialRxSegment: true);
        rows[513] = LogLine.RxPartialTerminator(514);
        log.AddRange(rows);
        Assert.Equal(rows[76..], log.GetRetainedLinesSnapshot());
        Assert.False(log.TryGetSearchLine(rows[75], out _));
        Assert.True(log.TryGetSearchLine(rows[512], out var fragment));
        Assert.True(log.TryGetSearchLine(rows[513], out var terminator));
        Assert.Equal(512, fragment.LineId);
        Assert.Equal("split-line", fragment.PayloadText);
        Assert.Equal(fragment, terminator);
        Assert.True(log.TryGetSearchLine(rows[^1], out var last));
        Assert.Equal("row 1100", last.PayloadText);
    }

    [Fact]
    public void HexSpanWritesOnlyTheSpacedPayload()
    {
        var input = new byte[65536];
        input[^1] = 0xAF;
        _ = HexFormatter.Format(input.AsSpan());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var formatted = HexFormatter.Format(input.AsSpan());
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(3 * input.Length - 1, formatted.Length);
        Assert.EndsWith("00 AF", formatted);
        Assert.InRange(bytes, 0, input.Length * 7);
    }

    [Fact]
    public async Task NativeHexDisplayIsByteExactButArbitraryDisplayTextIsNeverTrusted()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var input = Enumerable.Repeat((byte)0xAF, 32_768).ToArray();
        var source = Channel.CreateBounded<ReceivedByteChunk>(1);
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 1000);
        await pipeline.StartAsync(source.Reader, new SerialSettings(), deadline.Token);
        await source.Writer.WriteAsync(ReceivedByteChunk.CaptureAt(input, System.Diagnostics.Stopwatch.GetTimestamp(),
            endsAtNativeIdleBoundary: true), deadline.Token);
        source.Writer.Complete();
        await pipeline.DrainAsync(deadline.Token);
        var segment = await pipeline.Logs.ReadAsync(deadline.Token);
        var end = await pipeline.Logs.ReadAsync(deadline.Token);
        Assert.True(end.IsPartialRxTerminator);
        Assert.Equal(input, segment.RawBytes);
        Assert.Equal(segment.DisplayText, segment.FileText);
        Assert.StartsWith("AF AF AF", segment.DisplayText);
        Assert.Equal(string.Join(' ', Enumerable.Repeat("AF", 32)) + " ...", pipeline.LastRxRawBytesHexPreview);

        var log = new LogViewModel(100);
        log.SetRxDisplayMode(RxDisplayMode.Hex);
        log.SetShowTimestampInLogView(false);
        log.SetShowRxTxDirectionPrefixInLogView(false);
        log.AddRange(new[] { segment, end, LogLine.Rx("wrong", [0x12, 0x34], displayText: "AA BB", contentMode: LogRuleMatchMode.Hex) });
        var rows = log.GetVisibleSearchLinesSnapshot();
        Assert.Equal("12 34", rows[1]);
        Assert.Same(segment.DisplayText, rows[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DenseSearchKeepsNavigationAndAvoidsGrowingAndCopyingLargeResults(bool regex)
    {
        const int count = 32_769;
        var body = "RX < \tINFO " + new string('x', 160);
        var input = Enumerable.Range(1, count)
            .Select(id => new VisibleLogSearchLine(id, body, 5, LogDirection.Rx, 1700000000000L + id)).ToArray();
        var options = new VisibleLogSearchOptions(UseRegularExpression: regex);
        var pattern = regex ? @"(?<=^\t)INFO" : "INFO";
        var token = TestContext.Current.CancellationToken;
        _ = VisibleLogSearchEngine.Build(input[..2], pattern, options, token);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = VisibleLogSearchEngine.Build(input, pattern, options, token);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(count, result.TotalMatchCount);
        Assert.True(result.TryFind(16384, 1, out var position));
        Assert.True(result.TryGetNext(position, out var next));
        Assert.Equal(16385, result.GetLine(next).LineId);
        Assert.Equal(1700000016385L, result.GetLine(next).TimestampUnixMilliseconds);
        Assert.Equal(1, next.TabsBeforeMatch);
        Assert.True(result.TryGetPrevious(next, out var previous));
        Assert.Equal(position, previous);
        Assert.True(result.TryGetLast(out var last));
        Assert.Equal(body, result.GetLine(last).FullText);
        Assert.InRange(bytes, 0, count * 100L);
    }

    [Fact]
    public void SingleHitPages_DoNotAllocateMultiHitColumns()
    {
        var token = TestContext.Current.CancellationToken;
        const int count = 32768;
        var lines = Enumerable.Range(1, count)
            .Select(id => new VisibleLogSearchLine(id, "RX < 00 A5 FF", 5, LogDirection.Rx, id)).ToArray();
        _ = VisibleLogSearchEngine.Build(lines[..2], "A5", StringComparison.Ordinal, token);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var results = VisibleLogSearchEngine.Build(lines, "A5", StringComparison.Ordinal, token);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 0, count * 64L);
        Assert.Equal(count, results.MatchedLines.Count);
        Assert.True(results.TryGetLast(out var last));
        Assert.Equal(3, last.PayloadOffset);
        Assert.Equal(2, last.MatchLength);
        Assert.Equal(count, results.GetLine(last).TimestampUnixMilliseconds);
    }

    [Fact]
    public void OptionalMatchColumns_SurviveLateAllocationAndRetirement()
    {
        var token = TestContext.Current.CancellationToken;
        var lines = Enumerable.Range(1, 2300)
            .Select(id => new VisibleLogSearchLine(id, id switch
            {
                17 or 1024 or 2049 => "RX < \tA5\tA5",
                513 or 2048 => "RX < \tA5",
                1050 => "RX < " + string.Concat(Enumerable.Repeat("A5\t", 261)),
                _ => "RX < 01 A5"
            }, 5, LogDirection.Rx, id)).ToArray();
        var snapshot = VisibleLogSearchEngine.Build(lines, "A5", StringComparison.Ordinal, token);
        var expected = snapshot.MatchedLines.ToArray();
        for (var i = 0; i < 3; i++) snapshot.MatchedLines.CompactBefore(3000);
        Assert.Equal(expected, snapshot.MatchedLines.ToArray());
        Assert.Equal(2, snapshot.MatchedLines[16].LastTabsBeforeMatch);
        Assert.Equal(1, snapshot.MatchedLines[2047].LastTabsBeforeMatchEnd);
        Assert.Equal(260, snapshot.MatchedLines[1049].LastTabsBeforeMatch);
        Assert.True(snapshot.TryFind(1050, 3 * 259, out var result));
        Assert.Equal(result, snapshot.FindByGlobalIndex(result.GlobalMatchIndex, token));
    }

    [Fact]
    public void MixedRegexMatchesKeepPayloadAnchorsAndStalePageTextAcrossEviction()
    {
        var log = new LogViewModel(2050);
        var lines = Enumerable.Range(0, 2050)
            .Select(i => LogLine.Rx(i == 1024 ? "ONE\tTWO" : "ONE 한글 😀")).ToArray();
        log.AddRange(lines);
        var results = VisibleLogSearchEngine.Build(log.GetVisibleSearchContentSnapshot(),
            @"^|^ONE|(?<=\t)TWO|(?<=O)NE", new VisibleLogSearchOptions(UseRegularExpression: true),
            TestContext.Current.CancellationToken);
        log.AddRange(Enumerable.Repeat(LogLine.Rx("replaced"), 2050).ToArray());
        for (var i = 0; i < 10; i++)
            results.MatchedLines.CompactBefore(log.FirstRetainedVisibleLineId);
        Assert.Equal(2051, results.TotalMatchCount);
        Assert.EndsWith("ONE 한글 😀", results.MatchedLines[^1].FullText);
        Assert.True(results.TryFind(1025, 1, out var first));
        Assert.True(results.TryGetNext(first, out var second));
        Assert.Equal(4, second.PayloadOffset);
        Assert.Equal(1, second.TabsBeforeMatch);
        Assert.Equal(1025, second.GlobalMatchIndex);
        Assert.True(results.TryGetPrevious(second, out var again));
        Assert.Equal(first, again);
        Assert.EndsWith("ONE\tTWO", results.GetLine(again).FullText);
        Assert.Equal(2, results.GetMatchedLinePage(2, 1024).Count);
    }

    [Fact]
    public void RetiringSearchPagesLeavesLiveRowsSharedAndKeepsUnpairedSurrogates()
    {
        var lines = Enumerable.Range(1, 2049)
            .Select(i => new VisibleLogSearchLine(i, "RX < test " + i + (i == 1028 ? "\ud800" : ""), 5)).ToArray();
        var snapshot = VisibleLogSearchEngine.Build(lines, "test", StringComparison.Ordinal,
            TestContext.Current.CancellationToken);
        snapshot.MatchedLines.CompactBefore(1024);
        Assert.Same(lines[0].FullText, snapshot.MatchedLines[0].FullText);
        snapshot.MatchedLines.CompactBefore(1025);
        Assert.NotSame(lines[0].FullText, snapshot.MatchedLines[0].FullText);
        snapshot.MatchedLines.CompactBefore(2050);
        snapshot.MatchedLines.CompactBefore(2050);
        for (var i = 0; i < lines.Length; i++)
            Assert.Equal(lines[i].FullText, snapshot.MatchedLines[i].FullText);
    }
}

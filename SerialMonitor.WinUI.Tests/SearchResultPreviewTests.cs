using System.Runtime.CompilerServices;
using System.Text;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SearchResultPreviewTests
{
    [Fact]
    public void ARecycledLongTooltip_DoesNotKeepThePayloadCopyAlive()
    {
        var full = "RX < " + new string('x', 65536) + " ERROR";
        var row = VisibleSearchResultParser.Create(1, 0, 1, 65537, 1, full,
            LogDirection.Rx, "ERROR", cancellationToken: TestContext.Current.CancellationToken, payloadStart: 5);
        var copy = ReadLongBody(row);
        GC.Collect();
        Assert.False(copy.IsAlive);
        Assert.Equal(full[5..], row.MessageText);
        GC.KeepAlive(row);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReadLongBody(VisibleSearchResult row)
    {
        var text = row.MessageText;
        Assert.Same(text, row.MessageText);
        return new WeakReference(text);
    }

    [Fact]
    public void RepeatedBytes_FoldEachRunSeparatelyWithoutMovingSourceMatches()
    {
        const string prefix = "RX < ";
        const string packet = "00 A5 A5 A5 A5 A5 7E A5 A5 A5 A5 BA A5";
        var line = new VisibleLogSearchLine(3, prefix + packet, prefix.Length, LogDirection.Rx);
        var token = TestContext.Current.CancellationToken;
        var snapshot = VisibleLogSearchEngine.Build(new[] { line }, "a5", StringComparison.OrdinalIgnoreCase, token);
        var row = VisibleSearchResultParser.Create(1, 0, 3, 3, snapshot.MatchedLines[0].MatchCount,
            line.FullText, LogDirection.Rx, "a5", cancellationToken: token, payloadStart: prefix.Length);
        Assert.Equal("00 A5 ×5 7E A5 ×4 BA A5", row.MessagePreview);
        Assert.Equal("×10", row.RepeatCountText);
        Assert.Equal(packet, row.MessageText);
        Assert.Equal(3, row.MessageSegments.Count(s => s.IsMatch));
        Assert.Equal(row.MessagePreview, string.Concat(row.MessageSegments.Select(s => s.Text)));
        Assert.True(snapshot.TryGetFirst(out var pos));
        for (var i = 0; i < 9; i++) Assert.True(snapshot.TryGetNext(pos, out pos));
        Assert.Equal(packet.LastIndexOf("A5", StringComparison.Ordinal), pos.PayloadOffset);
    }

    [Theory]
    [InlineData("A5 A5 A5 A5 log", false)]
    [InlineData("A5 A5 A5 A5", true)]
    [InlineData("A5 A5  A5 A5", false)]
    [InlineData("A5 A5 a5 a5", false)]
    [InlineData("A5 A5 A5 A5 G0", false)]
    public void NonDumpOrRegex_DoesNotFold(string text, bool regex)
    {
        var row = VisibleSearchResultParser.Create(1, 0, 3, 0, 4, text, LogDirection.Rx,
            "A5", searchOptions: new(UseRegularExpression: regex), cancellationToken: TestContext.Current.CancellationToken, payloadStart: 0);
        Assert.Equal(text, row.MessagePreview);
        Assert.Equal(4, row.MessageSegments.Count(s => s.IsMatch));
    }

    [Fact]
    public void RepeatedByteCount_IsNotHighlightedAsPayloadAndCancellationIsObserved()
    {
        var data = string.Join(" ", Enumerable.Repeat("10", 10));
        var row = VisibleSearchResultParser.Create(1, 0, 1, 0, 10, data,
            LogDirection.Rx, "10", cancellationToken: TestContext.Current.CancellationToken, payloadStart: 0);
        Assert.Equal("10 ×10", row.MessagePreview);
        Assert.Equal("10", Assert.Single(row.MessageSegments, s => s.IsMatch).Text);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => SearchBytePreview.TryCreate(data, "10", new(), 10, canceled.Token));
    }

    [Fact]
    public void LongPrefixedRows_AllocateOnlyThePreviewUntilTheBodyIsRequested()
    {
        const string prefix = "[12:34:56.789] RX < ";
        var body = "ERROR " + new string('x', 65_530);
        var full = prefix + body;
        var matcher = new VisibleLogSearchMatcher("ERROR", new());
        VisibleSearchResult Row() => VisibleSearchResultParser.Create(1, 0, 1, 0, 1, full,
            LogDirection.Rx, searchMatcher: matcher, payloadStart: prefix.Length, timestampUnixMilliseconds: 0);
        _ = Row();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++) _ = Row();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 512 * 1024, $"64 previews allocated {allocated:N0} bytes");
        var row = Row();
        Assert.StartsWith("ERROR", row.MessagePreview);
        Assert.Equal(body, row.MessageText);
        Assert.Same(row.MessageText, row.MessageText);
        Assert.Same(full, row.FullText);
    }

    [Fact]
    public void PrefixedRegex_UsesPayloadAnchorsAndLookbehindEvenForLaterMatches()
    {
        const string prefix = "RX < ";
        const string text = "ERROR a😀 ERROR";
        var matcher = new VisibleLogSearchMatcher(@"^ERROR|(?<=😀 )ERROR$", new(UseRegularExpression: true));
        var preview = SearchResultPreview.Create(prefix + text, matcher, TestContext.Current.CancellationToken, prefix.Length);
        Assert.Equal(text, preview.Text);
        Assert.Equal(2, preview.Segments.Count(s => s.IsMatch));
    }

    [Fact]
    public void MatchBeyondNarrowRowWidth_IsMovedNearStartEvenForModerateLengthMessages()
    {
        var message = new string('x', 100) + " ERROR";
        var preview = SearchResultPreview.Create(message,
            new VisibleLogSearchMatcher("ERROR", new VisibleLogSearchOptions()), default);
        Assert.StartsWith("…", preview.Text);
        Assert.InRange(preview.Text.IndexOf("ERROR", StringComparison.Ordinal), 0, 13);
        Assert.Equal("ERROR", Assert.Single(preview.Segments.Where(segment => segment.IsMatch)).Text);
    }

    [Theory]
    [InlineData("ERROR", false)]
    [InlineData("(?<=prefix )ERROR", true)]
    [InlineData("ERROR$", true)]
    public void LateMatch_IsVisibleAndHighlightedWithoutChangingOriginalCoordinates(string query, bool regex)
    {
        var payload = new string('x', 4_000) + " prefix ERROR";
        var row = VisibleSearchResultParser.Create(1, 0, 42, 4_008, 1, "RX < " + payload,
            LogDirection.Rx, searchText: query, searchOptions: new VisibleLogSearchOptions(UseRegularExpression: regex),
            payloadStart: 5);
        Assert.StartsWith("…", row.MessagePreview);
        Assert.Contains("ERROR", row.MessagePreview);
        Assert.Equal("ERROR", Assert.Single(row.MessageSegments.Where(segment => segment.IsMatch)).Text);
        Assert.InRange(row.MessagePreview.Length, 1, 162);
        Assert.Equal(payload, row.MessageText);
        Assert.Equal("RX < " + payload, row.FullText);
        Assert.Equal(4_008, row.PayloadOffset);
        Assert.Equal(row.MessagePreview, string.Concat(row.MessageSegments.Select(segment => segment.Text)));
    }

    [Fact]
    public void AnchoredLongMatch_IsClippedAndHighlightedWithinBoundedPreview()
    {
        var message = "ERROR " + new string('x', 5_000);
        var preview = SearchResultPreview.Create(message,
            new VisibleLogSearchMatcher("^ERROR.*$", new VisibleLogSearchOptions(UseRegularExpression: true)), default);
        Assert.EndsWith("…", preview.Text);
        Assert.Equal(160, Assert.Single(preview.Segments.Where(segment => segment.IsMatch)).Text.Length);
        Assert.InRange(preview.Text.Length, 1, 162);
    }

    [Theory]
    [InlineData(199, 11)]
    [InlineData(100, 158)]
    public void CroppingEmoji_DoesNotSplitSurrogatePairs(int prefixLength, int padding)
    {
        var message = new string('x', prefixLength) + "😀" + new string('y', padding) + "ERROR" + new string('z', 200);
        var preview = SearchResultPreview.Create(message,
            new VisibleLogSearchMatcher("ERROR", new VisibleLogSearchOptions()), default);
        var encoding = new UnicodeEncoding(false, false, true);
        Assert.Equal(preview.Text, encoding.GetString(encoding.GetBytes(preview.Text)));
        Assert.Contains("ERROR", preview.Text);
    }

    [Fact]
    public void CanceledPreview_StopsBeforeMatching()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => SearchResultPreview.Create("ERROR",
            new VisibleLogSearchMatcher("ERROR", new VisibleLogSearchOptions()), cancellation.Token));
    }
}

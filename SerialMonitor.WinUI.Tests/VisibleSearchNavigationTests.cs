using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class VisibleSearchNavigationTests
{
    private const int PageSize = 1_000;

    [Fact]
    public void CombinedKeyRepeats_ReachTheRankAcrossLongRowsInEitherDirection()
    {
        var token = TestContext.Current.CancellationToken;
        var lines = new[]
        {
            new VisibleLogSearchLine(9, "A5", 0),
            new VisibleLogSearchLine(11, string.Concat(Enumerable.Repeat("\tA5", 32768)), 0),
            new VisibleLogSearchLine(20, "A5 A5", 0)
        };
        var snapshot = VisibleLogSearchEngine.Build(lines, "A5", StringComparison.Ordinal, token);
        Assert.True(snapshot.TryGetLast(out var last));
        var target = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, last, -30000, token);
        Assert.True(target.HasValue);
        Assert.Equal(2770, target.Value.GlobalMatchIndex);
        Assert.Equal(2770, target.Value.TabsBeforeMatch);
        Assert.Equal(last, VisibleSearchNavigation.ResolveNavigationPosition(snapshot, target, 30000, token));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            VisibleSearchNavigation.ResolveNavigationPosition(snapshot, target, int.MinValue, stopped.Token));
    }

    [Fact]
    public void RankedMatch_UsesOriginalOffsetsAcrossCheckpointsAndArchivedPages()
    {
        var lines = Enumerable.Range(1, 2100).Select(i => new VisibleLogSearchLine(i,
            i == 1001 ? "RX < " + string.Concat(Enumerable.Repeat("\tA5 ", 350)) : "RX < A5 x A5", 5)).ToArray();
        var token = TestContext.Current.CancellationToken;
        var snapshot = VisibleLogSearchEngine.Build(lines, "A5", StringComparison.OrdinalIgnoreCase, token);
        snapshot.MatchedLines.CompactBefore(1500);
        Assert.Null(snapshot.FindByGlobalIndex(-1, token));
        Assert.Null(snapshot.FindByGlobalIndex(snapshot.TotalMatchCount, token));
        Assert.True(snapshot.TryGetFirst(out var cursor));
        for (long i = 0; i < snapshot.TotalMatchCount; i++)
        {
            Assert.Equal(cursor, snapshot.FindByGlobalIndex(i, token));
            Assert.True(snapshot.TryGetNext(cursor, out cursor));
        }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => snapshot.FindByGlobalIndex(2222, stop.Token));
    }

    [Theory]
    [InlineData(1, true, 0)]
    [InlineData(-1, true, 349)]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 149)]
    public void GrowingResults_NewSearchRestartsWhileRefreshKeepsTheViewedLog(
        int movement, bool restart, int expectedIndex)
    {
        var original = BuildLines(300);
        Assert.True(original.TryFind(150, 0, out var viewed));
        var updated = BuildLines(350);

        var selected = VisibleSearchNavigation.ResolveSearchPosition(updated, movement,
            original.GetLine(viewed).LineId, viewed.PayloadOffset, restart);

        Assert.NotNull(selected);
        Assert.Equal(expectedIndex, selected.Value.GlobalMatchIndex);
    }

    [Fact]
    public void NewSearch_FromLaterPage_SelectsFirstPageEvenWhenOldLogStillMatches()
    {
        var updated = BuildLines(2_100);
        var selected = VisibleSearchNavigation.ResolveSearchPosition(updated, 1, 1_500, 0,
            restartFromBoundary: true);
        Assert.NotNull(selected);
        Assert.Equal(0, VisibleSearchNavigation.GetPageForPosition(updated, selected.Value, PageSize).PageIndex);
        Assert.Equal(0, selected.Value.GlobalMatchIndex);
    }

    [Fact]
    public void InitialPrevious_SelectsLastMatchingLineAndItsPage()
    {
        var snapshot = BuildLines(1_001);

        var position = VisibleSearchNavigation.ResolveSearchPosition(snapshot, -1, null, null);

        Assert.True(position.HasValue);
        Assert.Equal(1_000, position.Value.MatchedLineIndex);
        Assert.Equal(1_000, position.Value.GlobalMatchIndex);
        var page = VisibleSearchNavigation.GetPageForPosition(snapshot, position.Value, PageSize);
        Assert.Equal(new VisibleLogSearchPage(1, 2, 1_000, 1), page);
    }

    [Theory]
    [InlineData(999, 1, 1_000, 1)]
    [InlineData(1_000, -1, 999, 0)]
    [InlineData(1_000, 1, 0, 0)]
    [InlineData(0, -1, 1_000, 1)]
    public void Navigate_PageBoundaryAndWrap_SelectPageContainingMatch(
        int initialLineIndex,
        int movement,
        int expectedLineIndex,
        int expectedPageIndex)
    {
        var snapshot = BuildLines(1_001);
        Assert.True(snapshot.TryFind(initialLineIndex + 1, 0, out var initial));

        var position = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, initial, movement);

        Assert.True(position.HasValue);
        Assert.Equal(expectedLineIndex, position.Value.MatchedLineIndex);
        Assert.Equal(expectedPageIndex,
            VisibleSearchNavigation.GetPageForPosition(snapshot, position.Value, PageSize).PageIndex);
    }

    [Fact]
    public void MultipleMatchesInOneLine_PageUsesMatchingLineIndexInsteadOfMatchIndex()
    {
        var lines = Enumerable.Range(1, 1_001)
            .Select(index => new VisibleLogSearchLine(index, index == 1_000 ? "hit hit hit" : "hit", 0))
            .ToArray();
        var snapshot = VisibleLogSearchEngine.Build(lines, "hit", new VisibleLogSearchOptions());
        Assert.True(snapshot.TryFind(1_000, 0, out var firstInLine));

        var secondInLine = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, firstInLine, 1);
        Assert.True(secondInLine.HasValue);
        Assert.Equal(1_000, secondInLine.Value.GlobalMatchIndex);
        Assert.Equal(0, VisibleSearchNavigation.GetPageForPosition(snapshot, secondInLine.Value, PageSize).PageIndex);

        var nextLine = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, secondInLine, 2);
        Assert.True(nextLine.HasValue);
        Assert.Equal(1_000, nextLine.Value.MatchedLineIndex);
        Assert.Equal(1, VisibleSearchNavigation.GetPageForPosition(snapshot, nextLine.Value, PageSize).PageIndex);

        var previousInLine = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, nextLine, -1);
        Assert.True(previousInLine.HasValue);
        Assert.Equal(2, previousInLine.Value.OccurrenceInLine);
        Assert.Equal(0, VisibleSearchNavigation.GetPageForPosition(snapshot, previousInLine.Value, PageSize).PageIndex);
    }

    [Theory]
    [InlineData(int.MaxValue, 3)]
    [InlineData(int.MinValue, 3)]
    [InlineData(0, 1)]
    public void LargeMovement_WrapsWithoutIntegerOverflow(int movement, long expectedMatchIndex)
    {
        var snapshot = BuildLines(5);
        Assert.True(snapshot.TryFind(2, 0, out var initial));

        var position = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, initial, movement);

        Assert.True(position.HasValue);
        Assert.Equal(expectedMatchIndex, position.Value.GlobalMatchIndex);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 4)]
    [InlineData(2, 1)]
    [InlineData(-2, 3)]
    public void NavigationWithoutCurrentMatch_CountsInitialSelectionAsOneMovement(
        int movement,
        long expectedMatchIndex)
    {
        var snapshot = BuildLines(5);

        var position = VisibleSearchNavigation.ResolveNavigationPosition(snapshot, null, movement);

        Assert.True(position.HasValue);
        Assert.Equal(expectedMatchIndex, position.Value.GlobalMatchIndex);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 3)]
    public void RefreshExistingMatch_RestoresOrMovesRelativeToItsStableLineId(
        int movement,
        long expectedMatchIndex)
    {
        var snapshot = BuildLines(5);

        var position = VisibleSearchNavigation.ResolveSearchPosition(snapshot, movement, 3, 0);

        Assert.True(position.HasValue);
        Assert.Equal(expectedMatchIndex, position.Value.GlobalMatchIndex);
    }

    [Fact]
    public void TrimmedPreviousMatch_FallsBackToFirstOrLastAvailableMatch()
    {
        var snapshot = VisibleLogSearchEngine.Build(
            [new VisibleLogSearchLine(10, "hit", 0), new VisibleLogSearchLine(11, "hit", 0)],
            "hit",
            new VisibleLogSearchOptions());

        var next = VisibleSearchNavigation.ResolveSearchPosition(snapshot, 1, 1, 0);
        var previous = VisibleSearchNavigation.ResolveSearchPosition(snapshot, -1, 1, 0);

        Assert.True(next.HasValue);
        Assert.True(previous.HasValue);
        Assert.Equal(10, snapshot.GetLine(next.Value).LineId);
        Assert.Equal(11, snapshot.GetLine(previous.Value).LineId);
    }

    [Fact]
    public void EmptySnapshot_HasNoNavigationOrSearchPosition()
    {
        var snapshot = VisibleLogSearchEngine.Build([], "hit", new VisibleLogSearchOptions());

        Assert.Null(VisibleSearchNavigation.ResolveNavigationPosition(snapshot, null, int.MinValue));
        Assert.Null(VisibleSearchNavigation.ResolveSearchPosition(snapshot, -1, null, null));
    }

    [Fact]
    public void CanceledNavigation_DoesNotChangeSelection()
    {
        var snapshot = BuildLines(5);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            VisibleSearchNavigation.ResolveNavigationPosition(snapshot, null, 1, cancellation.Token));
    }

    private static VisibleLogSearchSnapshot BuildLines(int count) =>
        VisibleLogSearchEngine.Build(
            Enumerable.Range(1, count)
                .Select(index => new VisibleLogSearchLine(index, "hit", 0))
                .ToArray(),
            "hit",
            new VisibleLogSearchOptions());
}

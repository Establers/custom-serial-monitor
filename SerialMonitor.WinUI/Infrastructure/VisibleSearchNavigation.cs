namespace SerialMonitor.WinUI.Infrastructure;

internal static class VisibleSearchNavigation
{
    public static VisibleLogSearchPosition? ResolveNavigationPosition(
        VisibleLogSearchSnapshot snapshot,
        VisibleLogSearchPosition? currentPosition,
        int movement,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.TotalMatchCount == 0)
        {
            return null;
        }

        if (movement == 0)
        {
            return currentPosition;
        }

        // One forward step can resume the previous match. For key repeats
        // resolve the destination once instead of replaying intermediate hits.
        if (movement == 1 && currentPosition is { } current)
            return snapshot.TryGetNext(current, out var next) ? next : null;

        var origin = currentPosition?.GlobalMatchIndex ?? (movement > 0 ? -1L : 0L);
        var index = (origin + movement) % snapshot.TotalMatchCount;
        if (index < 0) index += snapshot.TotalMatchCount;
        return snapshot.FindByGlobalIndex(index, cancellationToken);
    }

    public static VisibleLogSearchPosition? ResolveSearchPosition(
        VisibleLogSearchSnapshot snapshot,
        int movement,
        long? previousLineId,
        int? previousPayloadOffset,
        bool restartFromBoundary = false)
    {
        var restoredPosition = default(VisibleLogSearchPosition);
        var restored = !restartFromBoundary && previousLineId.HasValue && previousPayloadOffset.HasValue &&
            snapshot.TryFind(previousLineId.Value, previousPayloadOffset.Value, out restoredPosition);
        VisibleLogSearchPosition selectedPosition;
        bool selected;
        if (restored)
        {
            if (movement > 0)
            {
                selected = snapshot.TryGetNext(restoredPosition, out selectedPosition);
            }
            else if (movement < 0)
            {
                selected = snapshot.TryGetPrevious(restoredPosition, out selectedPosition);
            }
            else
            {
                return restoredPosition;
            }
        }
        else
        {
            selected = movement < 0
                ? snapshot.TryGetLast(out selectedPosition)
                : snapshot.TryGetFirst(out selectedPosition);
        }

        return selected ? selectedPosition : null;
    }

    public static VisibleLogSearchPage GetPageForPosition(
        VisibleLogSearchSnapshot snapshot,
        VisibleLogSearchPosition position,
        int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        if (position.MatchedLineIndex < 0 || position.MatchedLineIndex >= snapshot.MatchedLines.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        return snapshot.GetMatchedLinePage(position.MatchedLineIndex / pageSize, pageSize);
    }
}

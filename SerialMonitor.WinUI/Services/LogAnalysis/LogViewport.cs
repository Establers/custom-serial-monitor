namespace SerialMonitor.WinUI.Services.LogAnalysis;

// Positions are zero-based ranks in the active (possibly filtered) result.
// No pixel extent, int-sized collection or scrollback proportional to the file.
internal readonly record struct LogViewport(long Count, int Visible)
{
    internal const int InitialRead = 128;
    internal long Maximum => Math.Max(0, Count - Visible);
    internal long Clamp(long first) => Math.Clamp(first, 0, Maximum);
    internal long FromThumb(double value) => value >= Maximum ? Maximum :
        value > 0 ? (long)Math.Round(value) : 0;
    internal long Anchor(long rank) => Clamp(rank - Visible / 3);
    internal int Length(long top) => (int)Math.Min(Visible, Count - Clamp(top));

    internal long Reveal(long top, long rank) => rank < top ? Clamp(rank) :
        rank - top >= Visible ? Clamp(rank - Visible + 1) : Clamp(top);

    internal long Resize(long top, long wanted, long selected, long pending, int previousVisible)
    {
        var first = Clamp(wanted);
        if (pending >= 0) return Reveal(first, pending);
        return wanted == top && selected >= top && selected - top < previousVisible
            ? Reveal(first, selected) : first;
    }

    // A thumb can move again before a disk read finishes. Show an intermediate
    // window only if it still advances toward the current destination.
    internal long? Presentation(long top, long wanted, long requested, long start, int length)
    {
        if (Covers(wanted, start, length)) return wanted;
        if (requested != Clamp(requested) || !Covers(requested, start, length)) return null;
        return top < requested && requested < wanted || top > requested && requested > wanted ? requested : null;
    }

    internal (long Start, int Length) Window(long top)
    {
        int length = (int)Math.Min(Count, Math.Max(InitialRead, Visible + 96));
        long start = Math.Clamp(top - (length - Visible) / 2, 0, Count - length);
        return (start, length);
    }

    internal bool Covers(long top, long start, int length) =>
        top >= start && top - start + Length(top) <= length;

    internal bool NearEdge(long top, long start, int length) =>
        start > 0 && top - start < 16 ||
        start + length < Count && start + length - top - Visible < 16;
}

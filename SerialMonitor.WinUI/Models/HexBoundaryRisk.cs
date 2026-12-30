using System.Diagnostics;

namespace SerialMonitor.WinUI.Models;

// Evidence of a blind interval between native reads, not a line error.
// None means no such interval was detected, not a guaranteed wire boundary.
[Flags]
public enum HexBoundaryRisk : byte
{
    None = 0,
    PossibleSplit = 1,
    PossibleMerge = 2
}

// A full interval read did not end on a driver-confirmed idle gap. Keep
// the subsequent queue sample for exactly one read on this same port.
internal readonly record struct FullReadWindow(long CompletedAt, long BufferedAt, uint Queued)
{
    internal HexBoundaryRisk Classify(long nextStart, uint queuedAtStart, int readCount, int idleMs)
    {
        if (CompletedAt <= 0 || queuedAtStart == 0 || readCount <= 0 || idleMs <= 0)
            return HexBoundaryRisk.None;

        var idle = TimeSpan.FromMilliseconds(idleMs);
        if (Stopwatch.GetElapsedTime(CompletedAt, nextStart) < idle)
            return HexBoundaryRisk.None;

        // No timely evidence for the first byte. It may have arrived
        // immediately after the empty sample, before the reader resumed.
        var risk = BufferedAt == 0 || Stopwatch.GetElapsedTime(CompletedAt, BufferedAt) >= idle
            ? HexBoundaryRisk.PossibleSplit : HexBoundaryRisk.None;

        // The original suffix is known, but the driver cannot timestamp
        // bytes added to it while there was no outstanding interval read.
        if (Queued > 0 && (queuedAtStart > Queued || (uint)readCount > Queued))
            risk |= HexBoundaryRisk.PossibleMerge;
        return risk;
    }
}

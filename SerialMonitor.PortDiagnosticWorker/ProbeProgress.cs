using System.Diagnostics;
using SerialMonitor.Core.Diagnostics;

namespace SerialMonitor.PortDiagnosticWorker;

// Aggregate only. Never put names, identifiers or object paths for skipped
// processes into the diagnostic channel. A match overrides partial coverage.
internal sealed class ProbeProgress
{
    internal const int MaximumProcesses = 1024;
    internal const int MaximumExaminedHandles = 100_000;
    internal const int MaximumStalledQueries = 8;
    internal const int ScanMilliseconds = 1400;
    internal const int QueryMilliseconds = 25;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private string? _stop;

    internal int Visited, Examined, Queries, Stalled;
    internal int AccessDenied, ProcessUnavailable, SnapshotUnavailable, Oversized;
    internal bool Truncated;
    private int Skipped => AccessDenied + ProcessUnavailable + SnapshotUnavailable + Oversized;

    internal bool Stop(bool nextProcess) => Stop(nextProcess, _clock.ElapsedMilliseconds);

    internal bool Stop(bool nextProcess, long elapsedMs)
    {
        // Latch the first exhausted budget. A later elapsed-time sample
        // while building the response must not change the termination reason.
        _stop ??= elapsedMs >= ScanMilliseconds ? "scan-deadline"
            : Examined >= MaximumExaminedHandles ? "handle-limit"
            : nextProcess && Visited >= MaximumProcesses ? "process-limit"
            : nextProcess && Stalled >= MaximumStalledQueries ? "stall-limit"
            : null;
        return _stop is not null;
    }

    internal bool QueryStalled()
    {
        if (++Stalled < MaximumStalledQueries) return false;
        _stop = "stall-limit";
        return true;
    }

    internal PortOwnerProbeReport Finish(string port, PortOwnerProcess? owner = null)
    {
        if (owner is not null) return Report(port, PortOwnerProbeStatus.Found, "matched", owner);
        var reason = _stop ?? (Truncated ? "process-list-full"
            : Stalled > 0 ? "query-timeout"
            : Oversized > 0 ? "snapshot-limit"
            : SnapshotUnavailable > 0 ? "snapshot-unavailable"
            : AccessDenied > 0 ? "access-denied"
            : ProcessUnavailable > 0 ? "process-unavailable"
            : null);
        return reason is null
            ? Report(port, PortOwnerProbeStatus.NotIdentified, "no-match")
            : Report(port, PortOwnerProbeStatus.Limited, reason);
    }

    internal PortOwnerProbeReport Report(string port, PortOwnerProbeStatus status, string reason,
        PortOwnerProcess? owner = null) =>
        new(1, port, status, owner is null ? [] : [owner], Skipped,
            FormattableString.Invariant($"reason={reason} workerMs={_clock.ElapsedMilliseconds} visited={Visited} examined={Examined} queries={Queries} stalled={Stalled} accessDenied={AccessDenied} processUnavailable={ProcessUnavailable} snapshotUnavailable={SnapshotUnavailable} oversized={Oversized} truncated={(Truncated ? 1 : 0)}"));
}

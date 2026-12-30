using System.Diagnostics;

namespace SerialMonitor.WinUI.Services;

// One settings operation owns this guard. A driver read can outlive the
// caller. Check the original cancellation sources at the last possible
// point before the first mutation, including after a native GetCommState.
internal sealed class SerialChangeGuard(CancellationToken caller, CancellationToken session,
    CancellationToken lifetime, TimeSpan timeout)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    internal bool WriteStarted { get; private set; }

    internal void BeginWrite()
    {
        // A failed write still requires verification and possibly rollback.
        if (WriteStarted) return;
        caller.ThrowIfCancellationRequested();
        session.ThrowIfCancellationRequested();
        lifetime.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(_started) >= timeout)
            throw new TimeoutException("Serial settings change expired before the driver write.");
        WriteStarted = true;
    }
}

namespace SerialMonitor.WinUI.Infrastructure;

// A hint from the log consumer when it runs out of ready input. No data
// moves here: a rejected hint leaves the timer and the original FIFO intact.
internal sealed class UiBatchWakeup(TimeSpan interval, TimeProvider clock,
    Func<Action, bool> post, Func<bool> eligible, Action drain)
{
    private long _lastDrain = long.MinValue;
    private int _pending;
    private volatile bool _stopped;

    public void Stop() => _stopped = true;
    public void Drained() => Interlocked.Exchange(ref _lastDrain, clock.GetTimestamp());

    private bool Ready()
    {
        var last = Interlocked.Read(ref _lastDrain);
        return !_stopped && (last == long.MinValue || clock.GetElapsedTime(last) >= interval) && eligible();
    }

    public void Request()
    {
        if (Volatile.Read(ref _pending) != 0 || !Ready() ||
            Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return;
        try
        {
            if (post(Run)) return;
        }
        catch (ObjectDisposedException) { /* The owning window already closed. */ }
        catch (Exception error)
        {
            // The dispatcher can disappear while the pipeline drains at shutdown.
            RuntimeDiagnostics.RecordError(nameof(UiBatchWakeup), error);
        }
        Stop();
        Volatile.Write(ref _pending, 0);
    }

    private void Run()
    {
        try
        {
            if (!Ready()) return;
            Drained();
            drain();
        }
        catch (Exception error)
        {
            Stop();
            RuntimeDiagnostics.RecordError(nameof(UiBatchWakeup), error);
        }
        finally { Volatile.Write(ref _pending, 0); }
    }
}

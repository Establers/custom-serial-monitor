namespace SerialMonitor.WinUI.Services;

// Writer-side accounting only. Never call the queue, driver or event handlers
// from this lock. The write task continuation may run much later, out of order.
internal sealed class SerialTxLedger
{
    private readonly object _gate = new();
    private long _generation, _written;
    private Exception? _issue;
    private bool _held, _recovered;

    internal long Written => Interlocked.Read(ref _written);
    internal bool Held => Volatile.Read(ref _held);
    internal Exception? Issue => Volatile.Read(ref _issue);

    // During startup an unblocked port can already account for TX from a
    // connection observer. Keep an existing hold until startup commits, and
    // never clear an issue recorded by the new generation itself.
    internal bool Connected(long generation, bool releaseHold = true)
    {
        lock (_gate)
        {
            if (generation <= _generation || (_held && !releaseHold)) return false;
            _generation = generation;
            Volatile.Write(ref _issue, null);
            Volatile.Write(ref _held, false);
            _recovered = false;
            return true;
        }
    }

    internal void Record(long generation, SerialWriteResult result)
    {
        lock (_gate)
        {
            if (generation != _generation || _held) return;
            if (result.Confirmed > 0) Interlocked.Add(ref _written, result.Confirmed);
            if (result.MustHold || result.Failure is SerialWriteTimeoutException or SerialQueueFullException or SerialQueueExpiredException)
            {
                Volatile.Write(ref _issue, result.Failure);
                Volatile.Write(ref _held, result.MustHold);
                _recovered = false;
            }
            else if (result.Failure is null && result.Confirmed > 0 && _issue is not null)
            {
                Volatile.Write(ref _issue, null);
                _recovered = true;
            }
        }
    }

    internal bool TakeRecovery(long generation)
    {
        lock (_gate)
        {
            if (!_recovered || generation != _generation) return false;
            _recovered = false;
            return true;
        }
    }
}

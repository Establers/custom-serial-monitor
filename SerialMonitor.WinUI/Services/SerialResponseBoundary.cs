using System.Diagnostics;

namespace SerialMonitor.WinUI.Services;

// Owned by the open port, including reads spanning a lease change. The TX worker samples the driver
// at the request boundary, even if the RX worker is asleep or publishing an
// earlier read. Only bytes already queued at that instant are ambiguous.
internal sealed class SerialResponseBoundary
{
    private uint _remaining;
    private long _stamp;
    private long _version;
    private bool _reading;
    private bool _sampling;
    internal bool Tracking { get; private set; }
    internal bool Verification { get; private set; }
    internal long CompletedAt { get; private set; }
    internal Exception? Failure { get; private set; }

    internal void Prepare(bool verification)
    {
        Verification = verification;
        Tracking = true;
    }

    internal void End()
    {
        lock (this)
        {
            Tracking = false;
            Failure = null;
            _remaining = 0;
            _version++;
            // Do not forget a read that began in the previous lease.
        }
    }

    // A non-empty queue can include bytes an outstanding read is about
    // to consume. Wait for that reservation, then query the driver again.
    // An empty queue never waits for a native idle interval.
    internal bool WaitForRead(uint queued, CancellationToken token)
    {
        if (queued == 0 || !_reading) return false;
        _sampling = true;
        try
        {
            while (_reading)
            {
                token.ThrowIfCancellationRequested();
                Monitor.Wait(this, 10);
            }
            return true;
        }
        finally { _sampling = false; }
    }

    // Called under the same lock as the queue sample. No user callbacks or
    // ReadFile/WriteFile calls run under this lock.
    internal void Mark(uint queued, bool completed)
    {
        _stamp = Stopwatch.GetTimestamp();
        _remaining = queued;
        _version++;
        CompletedAt = completed ? _stamp : 0;
        Failure = null;
    }

    internal void Invalidate(Exception error) => Failure = error;

    internal long Version => Volatile.Read(ref _version);

    // A delayed writer must not move a proven inline completion past
    // a reply that RX has already read. For a pending or flow-controlled
    // write, bytes could also have arrived during the stall.
    internal long CompletionBoundary(long signal, bool inlineWithoutFlow) =>
        inlineWithoutFlow && CompletedAt != 0 ? Math.Min(CompletedAt, signal) : CompletedAt;

    internal long BeginRead(long emptyVersion, ref int requested)
    {
        lock (this)
        {
            // A zero queue depth observed before a later TX sample cannot
            // clear it. A wake-up alone also says nothing about byte age.
            if (emptyVersion == _version) _remaining = 0;
            _reading = true;
            if (_remaining == 0) return 0;
            requested = (int)Math.Min((uint)requested, _remaining);
            return _stamp;
        }
    }

    internal void FinishRead(int count)
    {
        lock (this)
        {
            _remaining -= Math.Min(_remaining, (uint)count);
            _reading = false;
            if (_sampling) Monitor.PulseAll(this);
        }
    }
}

internal interface ISerialResponseTracking
{
    void PrepareResponse(bool verification);
}

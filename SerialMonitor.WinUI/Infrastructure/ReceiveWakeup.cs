using System.Diagnostics;
using System.Threading.Channels;

namespace SerialMonitor.WinUI.Infrastructure;

// Wake a stalled physical RX consumer without depending on a free pool
// thread. The native reader only signals the worker. No consumer runs on
// the serial callback or under the channel's admission lock.
internal sealed class ReceiveWakeup<T>(ChannelReader<T> reader)
{
    internal object Gate { get; } = new();
    private bool _started;
    private bool _closed;
    private Exception? _error;

    // Only the completion is allocated per outstanding wait. These fields
    // are detached under Gate before running a consumer that can wait again.
    private TaskCompletionSource<bool>? _pending;
    private CancellationToken _token;
    private CancellationTokenRegistration _registration;
    private bool _ready;
    private long _signaledAt;
    private bool _delivering, _backupQueued, _backupRequested;
    private static readonly TimeSpan BackupDelay = TimeSpan.FromMilliseconds(2);

    // The normal parser has one outstanding wait. The channel still owns
    // the bytes and handles overlapping waits, terminal states and errors.
    internal ValueTask<bool> WaitAsync(CancellationToken token)
    {
        lock (Gate)
        {
            if (_closed || _pending is not null || token.IsCancellationRequested || reader.TryPeek(out _))
                return reader.WaitToReadAsync(token);

            if (!_started)
            {
                var worker = new Thread(Run) { IsBackground = true, Name = "Serial RX delivery" };
                worker.UnsafeStart();
                _started = true;
            }

            _pending = new TaskCompletionSource<bool>();
            _token = token;
            _registration = token.UnsafeRegister(static (state, canceled) =>
                ((ReceiveWakeup<T>)state!).TrySignalCancellation(canceled), this);
            return new ValueTask<bool>(_pending.Task);
        }
    }

    // Unregister can race a callback already waiting for Gate. It must
    // never request a delivery on behalf of the next reader.
    internal bool TrySignalCancellation(CancellationToken canceled)
    {
        lock (Gate)
        {
            if (_pending is null || canceled != _token || !canceled.IsCancellationRequested) return false;
            Wake();
            return true;
        }
    }

    // Both calls run under Gate, shared with the byte budget. Publication
    // cannot slip between the empty check and installing the wait.
    internal void SignalData()
    {
        if (_pending is null) return;
        if (_ready)
        {
            // The reader was signaled but hasn't claimed this wait yet.
            // Only another admission after the grace period can ask for help.
            if (!_backupRequested && Stopwatch.GetElapsedTime(_signaledAt) >= BackupDelay)
                RequestBackup();
            return;
        }
        _ready = true;
        _signaledAt = Stopwatch.GetTimestamp();
        Wake();
    }

    internal void Complete(Exception? error)
    {
        _error = error;
        _closed = true;
        if (_started) Wake();
    }

    private void Wake()
    {
        Monitor.Pulse(Gate);
        // An inline consumer can request its next read and synchronously
        // wait for it before returning. Never make it wait for itself.
        // Coalesce overlaps. The delivery worker can still win the race.
        if (_delivering && _pending is not null) RequestBackup();
    }

    private void RequestBackup()
    {
        // The request belongs to this wait. A queued callback may help a
        // later wait only if that wait independently requests assistance.
        _backupRequested = true;
        if (_backupQueued) return;
        _backupQueued = true;
        ThreadPool.UnsafeQueueUserWorkItem(static signal => signal.DeliverNext(backup: true), this, preferLocal: false);
    }

    private void Run()
    {
        while (DeliverNext(backup: false)) { }
    }

    private bool DeliverNext(bool backup)
    {
        TaskCompletionSource<bool> wait;
        CancellationToken token;
        CancellationTokenRegistration registration;
        bool ready;
        lock (Gate)
        {
            if (backup)
            {
                _backupQueued = false;
                if (!_backupRequested) return false;
            }
            else _delivering = false;
            while (!_closed && !_ready && !_token.IsCancellationRequested)
            {
                if (backup) return false;
                Monitor.Wait(Gate);
            }
            if (_pending is null) return false;
            if (!backup) _delivering = true;

            wait = _pending;
            token = _token;
            registration = _registration;
            ready = _ready;
            _pending = null;
            _token = default;
            _registration = default;
            _ready = false;
            _backupRequested = false;
        }

        // Inline continuations are intentional on the separate delivery thread.
        registration.Unregister();
        if (token.IsCancellationRequested) wait.TrySetCanceled(token);
        else if (ready) wait.TrySetResult(true);
        else if (_error is OperationCanceledException canceled) wait.TrySetCanceled(canceled.CancellationToken);
        else if (_error is not null) wait.TrySetException(_error);
        else wait.TrySetResult(false);
        return true;
    }
}

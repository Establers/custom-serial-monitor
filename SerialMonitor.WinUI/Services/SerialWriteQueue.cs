using System.Diagnostics;

namespace SerialMonitor.WinUI.Services;

// A linked token wakes a blocked wait, but may lag behind its sources.
// Recheck the sources at each dispatch, even if a callback is blocked.
internal readonly record struct SerialWriteSources(
    CancellationToken Caller, CancellationToken Session, CancellationToken Lifetime)
{
    internal void Check()
    {
        Caller.ThrowIfCancellationRequested();
        Session.ThrowIfCancellationRequested();
        Lifetime.ThrowIfCancellationRequested();
    }
}

// A manual TX may wait in the bridge before its callback reaches the
// physical FIFO. Carry the original deadline and cancellation signals
// through its async callback. Never retain the payload in the context.
internal readonly record struct SerialQueueWait(long Started, TimeSpan Limit)
{
    private sealed record Dispatch(SerialQueueWait Budget, SerialWriteSources Sources);
    private sealed class Scope
    {
        public volatile Dispatch? Current;
    }
    private static readonly AsyncLocal<Scope?> Manual = new();
    private Dispatch? Source { get; init; }
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);
    internal static SerialQueueWait Begin(TimeSpan limit) => new(Stopwatch.GetTimestamp(), limit);
    internal TimeSpan Remaining => Limit - Stopwatch.GetElapsedTime(Started);

    internal static SerialQueueWait ForWrite(TimeSpan limit)
    {
        if (Manual.Value?.Current is not { } source) return Begin(limit);
        var wait = source.Budget.Remaining < limit ? source.Budget : Begin(limit);
        return wait with { Source = source };
    }

    internal void CheckCancellation(CancellationToken token)
    {
        // IsCancellationRequested is published before registered callbacks
        // propagate it to linked tokens. The driver gate may open in between.
        token.ThrowIfCancellationRequested();
        Source?.Sources.Check();
    }

    internal async Task DispatchAsync(Func<CancellationToken, Task> transmit, CancellationToken token,
        CancellationToken caller = default, CancellationToken bridge = default)
    {
        var previous = Manual.Value;
        var scope = new Scope { Current = new Dispatch(this, new(caller, token, bridge)) };
        Manual.Value = scope;
        try
        {
            token.ThrowIfCancellationRequested();
            caller.ThrowIfCancellationRequested();
            bridge.ThrowIfCancellationRequested();
            if (Remaining <= TimeSpan.Zero) throw new SerialQueueExpiredException();
            await transmit(token).ConfigureAwait(false);
        }
        finally
        {
            // A worker's captured ExecutionContext can outlive this request.
            scope.Current = null;
            Manual.Value = previous;
        }
    }
}

// One lazy sender per open port. The caller retains the payload until the
// driver has completed the write. An accepted queue item is never a TX ack.
internal sealed class SerialWriteQueue(Action<ReadOnlyMemory<byte>, CancellationToken> write,
    SemaphoreSlim? driverGate = null, SerialTxLedger? ledger = null, long generation = 0,
    TimeSpan? maxWait = null) : IDisposable
{
    internal const int MaxRequests = 128;
    internal const int MaxBytes = 4 * 1024 * 1024;
    private readonly TimeSpan _maxWait = maxWait ?? SerialQueueWait.DefaultLimit;
    private readonly LinkedList<Request> _pending = new();
    private Timer? _expiry;
    private Task? _worker;
    private int _count, _bytes, _peakBytes;
    private Request? _active;
    private string? _hold;
    private bool _closed;
    internal int PendingBytes => Volatile.Read(ref _bytes);

    internal SerialQueueSnapshot Snapshot()
    {
        lock (_pending)
        {
            // A later manual request can include time spent waiting for the
            // bridge before it joined this FIFO. At most 128 requests.
            long oldest = _active?.QueuedAt ?? 0;
            foreach (var item in _pending)
                if (oldest == 0 || item.QueuedAt < oldest) oldest = item.QueuedAt;
            return new(_count, _bytes, _peakBytes, oldest == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(oldest), _hold);
        }
    }

    internal ValueTask Enqueue(ReadOnlyMemory<byte> bytes, CancellationToken token, SerialWriteSources sources = default)
    {
        token.ThrowIfCancellationRequested();
        sources.Check();
        if (bytes.IsEmpty) return ValueTask.CompletedTask;
        lock (_pending)
        {
            if (_hold is not null) throw new SerialTxBlockedException(_hold);
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_count >= MaxRequests || bytes.Length > MaxBytes - _bytes)
            {
                var error = new SerialQueueFullException();
                ledger?.Record(generation, new(bytes.Length, error));
                throw error;
            }
            _worker ??= Task.Factory.StartNew(Drain, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var request = new Request(this, bytes, token, sources);
            request.Node = _pending.AddLast(request);
            _count++;
            _bytes += bytes.Length;
            _peakBytes = Math.Max(_peakBytes, _bytes);
            // Register last: an already canceled token invokes us inline.
            request.Registration = token.UnsafeRegister(static state =>
            {
                var item = (Request)state!;
                item.Owner.CancelWaiting(item);
            }, request);
            if (_count > 1 && (_pending.Count == 1 || request.Wait.Remaining < _pending.First!.Value.Wait.Remaining))
                ScheduleExpiryLocked();
            Monitor.Pulse(_pending);
            return new ValueTask(request.Completion.Task);
        }
    }

    private void CancelWaiting(Request request)
    {
        lock (_pending)
        {
            // Once dequeued, only the writer may release the caller's buffer.
            if (request.Node is null) return;
            RemoveLocked(request);
            if (_expiry is not null) ScheduleExpiryLocked();
        }
        request.Completion.TrySetCanceled(request.Token);
    }

    private void RemoveLocked(Request item)
    {
        _pending.Remove(item.Node!);
        item.Node = null;
        _bytes -= item.Payload.Length;
        _count--;
    }

    private void ScheduleExpiryLocked()
    {
        if (_pending.First is not { } first)
        {
            _expiry?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
        // At most one timer per port, and none for uncontended traffic.
        _expiry ??= new Timer(ExpireWaiting);
        // A manual command behind a more recent write can expire first.
        var remaining = first.Value.Wait.Remaining;
        for (var node = first.Next; node is not null; node = node.Next)
        {
            var next = node.Value.Wait.Remaining;
            if (next < remaining) remaining = next;
        }
        _expiry.Change(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)), Timeout.Infinite);
    }

    private void ExpireWaiting(object? state)
    {
        lock (_pending)
        {
            if (_closed) return;
            for (var node = _pending.First; node is not null;)
            {
                var item = node.Value;
                node = node.Next;
                if (item.Wait.Remaining > TimeSpan.Zero) continue;
                RemoveLocked(item);
                item.Registration.Unregister();
                if (item.Token.IsCancellationRequested) item.Completion.TrySetCanceled(item.Token);
                else
                {
                    var error = new SerialQueueExpiredException();
                    ledger?.Record(generation, new(item.Payload.Length, error));
                    item.Completion.TrySetException(error);
                }
            }
            ScheduleExpiryLocked();
        }
    }

    private void Drain()
    {
        while (true)
        {
            Request request;
            lock (_pending)
            {
                while (!_closed && _pending.Count == 0) Monitor.Wait(_pending);
                if (_closed) return;
                request = _pending.First!.Value;
                _pending.RemoveFirst();
                request.Node = null;
                _active = request;
                if (_pending.Count > 0 || _expiry is not null) ScheduleExpiryLocked();
            }
            // Never wait for a cancellation callback under the queue lock.
            request.Registration.Dispose();
            Exception? failure = null;
            try
            {
                var token = request.Token;
                request.CheckCancellation();
                var remaining = request.Wait.Remaining;
                if (remaining <= TimeSpan.Zero || driverGate?.Wait(remaining, token) == false)
                    throw new SerialQueueExpiredException();
                try
                {
                    // Recheck before dispatch even if the timer was delayed.
                    if (request.Wait.Remaining <= TimeSpan.Zero)
                        throw new SerialQueueExpiredException();
                    request.CheckCancellation();
                    write(request.Payload, token);
                }
                finally { driverGate?.Release(); }
            }
            catch (Exception ex) { failure = ex; }

            lock (_pending)
            {
                _bytes -= request.Payload.Length;
                _count--;
                _active = null;
                var result = new SerialWriteResult(request.Payload.Length, failure);
                // Publish accounting in FIFO order, before asynchronous
                // continuations can complete out of order or reconnect.
                if (result.MustHold) _hold = failure!.Message;
                ledger?.Record(generation, result);
                if (result.MustHold || failure is not null and not OperationCanceledException
                        and not SerialWriteTimeoutException and not SerialQueueExpiredException)
                    StopLocked();
            }
            if (failure is OperationCanceledException) request.Completion.TrySetCanceled(request.Token);
            else if (failure is not null) request.Completion.TrySetException(failure);
            else request.Completion.TrySetResult();
        }
    }

    private void StopLocked()
    {
        _closed = true;
        _expiry?.Dispose();
        _expiry = null;
        RejectPendingLocked();
        Monitor.Pulse(_pending);
    }

    private void RejectPendingLocked()
    {
        while (_pending.First is { } node)
        {
            var request = node.Value;
            RemoveLocked(request);
            request.Registration.Unregister();
            if (request.Token.IsCancellationRequested) request.Completion.TrySetCanceled(request.Token);
            else if (_hold is not null) request.Completion.TrySetException(new SerialTxBlockedException(_hold));
            else request.Completion.TrySetException(new IOException("Serial port closed before queued TX started."));
        }
    }

    public void Dispose()
    {
        lock (_pending) StopLocked();
        _worker?.GetAwaiter().GetResult();
    }

    // Only the single writer calls this, immediately before each native part.
    internal void CheckActiveCancellation() => _active?.CheckCancellation();

    private sealed class Request(SerialWriteQueue owner, ReadOnlyMemory<byte> payload,
        CancellationToken token, SerialWriteSources sources)
    {
        internal readonly SerialWriteQueue Owner = owner;
        internal readonly ReadOnlyMemory<byte> Payload = payload;
        internal readonly CancellationToken Token = token;
        internal readonly SerialQueueWait Wait = SerialQueueWait.ForWrite(owner._maxWait);
        internal long QueuedAt => Wait.Started;
        internal LinkedListNode<Request>? Node;
        internal CancellationTokenRegistration Registration;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void CheckCancellation()
        {
            Wait.CheckCancellation(Token);
            sources.Check();
        }
    }
}

internal readonly record struct SerialQueueSnapshot(int Count, int Bytes, int PeakBytes, TimeSpan Oldest, string? Hold);

internal readonly record struct SerialWriteResult(int Requested, Exception? Failure)
{
    public int Confirmed => Failure switch
    {
        null => Requested,
        SerialWriteTimeoutException timeout => timeout.Written,
        SerialWriteInterruptedException interrupted => interrupted.Written,
        { InnerException: SerialWriteInterruptedException partial } => partial.Written,
        _ => 0
    };

    public bool MustHold => Failure is SerialWriteInterruptedException or SerialWriteTimeoutException { Written: > 0 };
}

internal sealed class SerialTxBlockedException(string reason)
    : InvalidOperationException($"TX paused. No further bytes submitted. Check the device and reconnect. {reason}");

internal sealed class SerialWriteInterruptedException(int written, int requested, bool uncertain, Exception cause)
    : IOException($"Serial TX interrupted ({written}/{requested} bytes confirmed). " +
        (uncertain ? "The last write is unconfirmed. " : "") + "Check the device and reconnect.", cause)
{
    public int Written { get; } = written;
    public bool Uncertain { get; } = uncertain;
}

internal sealed class SerialQueueFullException()
    : InvalidOperationException("Serial TX queue is full (128 requests / 4 MiB). No bytes were submitted.");

internal sealed class SerialQueueExpiredException()
    : TimeoutException("Serial TX expired while waiting. No bytes were submitted.");

internal sealed class SerialWriteTimeoutException(int written, int requested)
    : TimeoutException($"Serial TX timed out ({written}/{requested} bytes). " +
        (written == 0 ? "Check flow control and the device before sending again." : "TX paused. Check the device and reconnect."))
{
    public int Written { get; } = written;
}

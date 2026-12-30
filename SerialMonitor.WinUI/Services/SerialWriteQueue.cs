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

// Carry the original cancellation signals through async bridge callbacks.
// Only manual TX starts its deadline before reaching the physical FIFO.
internal readonly record struct SerialQueueWait(long Started, TimeSpan Limit)
{
    private sealed record Dispatch(SerialQueueWait? Budget, SerialWriteSources Sources);
    private sealed class Scope : IDisposable
    {
        public volatile Dispatch? Current;
        public void Dispose() => Current = null;
    }
    private static readonly AsyncLocal<Scope?> Active = new();
    private Dispatch? Source { get; init; }
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);
    internal static SerialQueueWait Begin(TimeSpan limit) => new(Stopwatch.GetTimestamp(), limit);
    internal long DueAt => Started + (long)Math.Ceiling(Limit.TotalSeconds * Stopwatch.Frequency);
    internal TimeSpan Remaining => Limit - Stopwatch.GetElapsedTime(Started);

    // Bind once at entry to each async bridge worker. Match the worker
    // token so unrelated writes by observers cannot inherit this lifetime.
    internal static IDisposable? BindBridge(CancellationToken run, CancellationToken lifetime)
    {
        if (!run.CanBeCanceled || !lifetime.CanBeCanceled || run == lifetime) return null;
        return Active.Value = new Scope { Current = new Dispatch(null, new(run, default, lifetime)) };
    }

    internal static SerialQueueWait ForWrite(TimeSpan limit, CancellationToken token = default,
        CancellationToken caller = default)
    {
        if (Active.Value?.Current is not { } source) return Begin(limit);
        if (source.Budget is null && source.Sources.Caller != token && source.Sources.Caller != caller)
            return Begin(limit);
        var wait = source.Budget is { } budget && budget.Remaining < limit ? budget : Begin(limit);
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
        var previous = Active.Value;
        var scope = new Scope { Current = new Dispatch(this, new(caller, token, bridge)) };
        Active.Value = scope;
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
            scope.Dispose();
            Active.Value = previous;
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
    // One lock protects links, cancellation and combined request/byte limits.
    // The request itself is the list node; no extra allocation per write.
    private readonly object _pending = new();
    private Request? _first, _last;
    private Timer? _expiry;
    private long _armedUntil;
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
            for (var item = _first; item is not null; item = item.Next)
                if (oldest == 0 || item.QueuedAt < oldest) oldest = item.QueuedAt;
            return new(_count, _bytes, _peakBytes, oldest == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(oldest), _hold);
        }
    }

    // Bridge start can pay the thread startup cost before the first
    // command. Preparing an empty queue never transmits anything.
    internal void PrepareWorker()
    {
        lock (_pending)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            StartWorkerLocked();
        }
    }

    private void StartWorkerLocked()
    {
        if (_worker is not null) return;
        // This worker lives for the port lifetime. Never root the
        // first sender's AsyncLocal state or reuse it on later sends.
        using var flow = ExecutionContext.SuppressFlow();
        _worker = Task.Factory.StartNew(Drain, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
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
            StartWorkerLocked();
            var request = new Request(this, bytes, token, sources);
            request.Previous = _last;
            if (_last is null) _first = request;
            else _last.Next = request;
            _last = request;
            _count++;
            _bytes += bytes.Length;
            _peakBytes = Math.Max(_peakBytes, _bytes);
            // Register last: an already canceled token invokes us inline.
            request.Registration = token.UnsafeRegister(static state =>
            {
                var item = (Request)state!;
                item.Owner.CancelWaiting(item);
            }, request);
            if (_count > 1 && request.Queued)
            {
                // The second admission can race the first dequeue. A bridge
                // request may also be older than the physical FIFO head.
                long due = Math.Min(request.Wait.DueAt, _first!.Wait.DueAt);
                if (_armedUntil == 0 || due < _armedUntil) ArmExpiryLocked(due);
            }
            // A busy worker drains the rest of the FIFO without sleeping.
            if (ReferenceEquals(_first, request) && _active is null) Monitor.Pulse(_pending);
            return new ValueTask(request.Task);
        }
    }

    private void CancelWaiting(Request request)
    {
        lock (_pending)
        {
            // Once dequeued, only the writer may release the caller's buffer.
            if (!request.Queued) return;
            RemoveLocked(request);
        }
        request.TrySetCanceled(request.Token);
    }

    private void UnlinkLocked(Request item)
    {
        if (item.Previous is null) _first = item.Next;
        else item.Previous.Next = item.Next;
        if (item.Next is null) _last = item.Previous;
        else item.Next.Previous = item.Previous;
        item.Next = item.Previous = null;
        item.Queued = false;
    }

    private void RemoveLocked(Request item)
    {
        UnlinkLocked(item);
        _bytes -= item.Payload.Length;
        _count--;
    }

    // A removed request can only leave an early wake-up. Recompute once
    // on that wake-up instead of scanning all waiters on every removal.
    private void ArmExpiryLocked(long due)
    {
        if (_expiry is null)
        {
            using var flow = ExecutionContext.SuppressFlow();
            _expiry = new Timer(ExpireWaiting);
        }
        _armedUntil = due;
        double ms = (due - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
        _expiry.Change((int)Math.Clamp(Math.Ceiling(ms), 1, int.MaxValue), Timeout.Infinite);
    }

    private void ExpireWaiting(object? state)
    {
        lock (_pending)
        {
            if (_closed) return;
            _armedUntil = 0;
            long now = Stopwatch.GetTimestamp(), nextDue = long.MaxValue;
            for (var node = _first; node is not null;)
            {
                var item = node;
                node = item.Next;
                long due = item.Wait.DueAt;
                if (due > now)
                {
                    nextDue = Math.Min(nextDue, due);
                    continue;
                }
                RemoveLocked(item);
                item.Registration.Unregister();
                if (item.Token.IsCancellationRequested) item.TrySetCanceled(item.Token);
                else
                {
                    var error = new SerialQueueExpiredException();
                    ledger?.Record(generation, new(item.Payload.Length, error));
                    item.TrySetException(error);
                }
            }
            if (nextDue != long.MaxValue) ArmExpiryLocked(nextDue);
        }
    }

    private void Drain()
    {
        while (DispatchNext()) { }
    }

    // End the request's stack frame before blocking for the next write.
    // An idle port must not keep the last caller's payload alive.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool DispatchNext()
    {
        Request request;
        lock (_pending)
        {
            while (!_closed && _first is null) Monitor.Wait(_pending);
            if (_closed) return false;
            request = _first!;
            UnlinkLocked(request);
            _active = request;
        }
        // Never wait for a cancellation callback under the queue lock.
        request.Registration.Dispose();
        Exception? failure = null;
        try
        {
            var token = request.Token;
            request.CheckCancellation();
            // Avoid timed-wait setup on an idle port. Deadline and
            // cancellation are still checked under the gate before TX.
            if (driverGate is not null && !driverGate.Wait(0))
            {
                var remaining = request.Wait.Remaining;
                if (remaining <= TimeSpan.Zero || !driverGate.Wait(remaining, token))
                    throw new SerialQueueExpiredException();
            }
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
        if (failure is OperationCanceledException) request.TrySetCanceled(request.Token);
        else if (failure is not null) request.TrySetException(failure);
        else request.TrySetResult();
        return true;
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
        while (_first is { } request)
        {
            RemoveLocked(request);
            request.Registration.Unregister();
            if (request.Token.IsCancellationRequested) request.TrySetCanceled(request.Token);
            else if (_hold is not null) request.TrySetException(new SerialTxBlockedException(_hold));
            else request.TrySetException(new IOException("Serial port closed before queued TX started."));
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
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly SerialWriteQueue Owner = owner;
        internal readonly ReadOnlyMemory<byte> Payload = payload;
        internal readonly CancellationToken Token = token;
        internal readonly SerialQueueWait Wait = SerialQueueWait.ForWrite(owner._maxWait, token, sources.Caller);
        internal long QueuedAt => Wait.Started;
        internal Request? Previous, Next;
        internal bool Queued = true;
        internal CancellationTokenRegistration Registration;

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

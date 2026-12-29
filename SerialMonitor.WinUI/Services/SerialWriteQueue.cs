namespace SerialMonitor.WinUI.Services;

// One lazy sender per open port. The caller retains the payload until the
// driver has completed the write. An accepted queue item is never a TX ack.
internal sealed class SerialWriteQueue(Action<ReadOnlyMemory<byte>, CancellationToken> write,
    SemaphoreSlim? driverGate = null) : IDisposable
{
    internal const int MaxRequests = 128;
    internal const int MaxBytes = 4 * 1024 * 1024;
    private readonly Queue<Request> _pending = new();
    private Task? _worker;
    private int _count, _bytes;
    private bool _closed;
    internal int PendingBytes => Volatile.Read(ref _bytes);

    internal ValueTask Enqueue(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.IsEmpty) return ValueTask.CompletedTask;
        lock (_pending)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_count >= MaxRequests || bytes.Length > MaxBytes - _bytes)
                throw new SerialQueueFullException();
            _worker ??= Task.Factory.StartNew(Drain, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var request = new Request(bytes, token);
            _pending.Enqueue(request);
            _count++;
            _bytes += bytes.Length;
            Monitor.Pulse(_pending);
            return new ValueTask(request.Completion.Task);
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
                request = _pending.Dequeue();
            }
            // Unregister before touching memory. If queued cancellation won,
            // the caller is already allowed to reuse the payload.
            request.Registration.Dispose();
            Exception? failure = null;
            try
            {
                var token = request.Token;
                token.ThrowIfCancellationRequested();
                driverGate?.Wait(token);
                try { write(request.Payload, token); }
                finally { driverGate?.Release(); }
            }
            catch (Exception ex) { failure = ex; }

            lock (_pending)
            {
                _bytes -= request.Payload.Length;
                _count--;
                if (failure is not null and not OperationCanceledException and not TimeoutException)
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
        while (_pending.TryDequeue(out var request))
        {
            _bytes -= request.Payload.Length;
            _count--;
            request.Registration.Dispose();
            if (request.Token.IsCancellationRequested) request.Completion.TrySetCanceled(request.Token);
            else request.Completion.TrySetException(new IOException("Serial port closed before queued TX started."));
        }
        Monitor.Pulse(_pending);
    }

    public void Dispose()
    {
        lock (_pending) StopLocked();
        _worker?.GetAwaiter().GetResult();
    }

    private sealed class Request
    {
        internal readonly ReadOnlyMemory<byte> Payload;
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenRegistration Registration;

        internal Request(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            Payload = payload;
            Token = token;
            Registration = token.UnsafeRegister(static state =>
            {
                var request = (Request)state!;
                request.Completion.TrySetCanceled(request.Token);
            }, this);
        }
    }
}

internal sealed class SerialQueueFullException()
    : InvalidOperationException("Serial TX queue is full (128 requests / 4 MiB). No bytes were submitted.");

internal sealed class SerialWriteTimeoutException(int written, int requested)
    : TimeoutException($"Serial TX timed out ({written}/{requested} bytes). Check flow control and the device before sending again.")
{
    public int Written { get; } = written;
}

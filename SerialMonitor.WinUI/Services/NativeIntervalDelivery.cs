using System.Collections.Concurrent;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// The driver must keep seeing interval reads while a capture subscriber or
// the parser is busy. Transfer the existing parser rental, never the native
// buffer (it is reused by the very next ReadFile).
internal readonly record struct IntervalRead(
    ReceivedByteChunk Chunk,
    long BacklogSince,
    SerialRxSubscriptions.Entry[] Borrowed,
    SerialRxSubscriptions.Entry[] Captures,
    object? Bridge);

internal sealed class NativeIntervalDelivery : IDisposable
{
    // At most 16 x 64 KiB queued, plus one read on either side. Once full,
    // backpressure reaches the driver rather than dropping arbitrary bytes.
    internal const int Capacity = 16;
    private readonly BlockingCollection<IntervalRead> _pending = new(Capacity);
    private readonly CancellationTokenSource _reader;
    private readonly Task _worker;

    internal NativeIntervalDelivery(Action<IntervalRead> publish, CancellationToken lifetime)
    {
        _reader = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _worker = Task.Factory.StartNew(() =>
        {
            try
            {
                while (PublishNext(publish)) { }
            }
            catch
            {
                // Wake either the native wait or a producer blocked on space.
                // Dispose rethrows the delivery failure to the session owner.
                _reader.Cancel();
                throw;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal CancellationToken ReadToken => _reader.Token;

    // A parked publisher should not retain a completed rental or detached
    // subscribers through an iterator's Current or its own stack frame.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool PublishNext(Action<IntervalRead> publish)
    {
        if (!_pending.TryTake(out var read, Timeout.Infinite)) return false;
        publish(read);
        return true;
    }

    internal void Post(IntervalRead read)
    {
        try
        {
            if (!_pending.TryAdd(read)) _pending.Add(read, ReadToken);
        }
        catch
        {
            read.Chunk.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _pending.CompleteAdding();
        try { _worker.GetAwaiter().GetResult(); }
        finally
        {
            while (_pending.TryTake(out var read)) read.Chunk.Dispose();
            _reader.Dispose();
            _pending.Dispose();
        }
    }
}

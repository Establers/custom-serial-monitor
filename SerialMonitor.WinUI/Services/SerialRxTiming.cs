using System.Diagnostics;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal sealed class TrafficNotifications
{
    private long _last = -1;

    internal bool TryNotify(long now)
    {
        long last = Volatile.Read(ref _last);
        if (last >= 0 && now - last < Stopwatch.Frequency / 4) return false;
        return Interlocked.CompareExchange(ref _last, now, last) == last;
    }
}

internal readonly record struct SerialDeliveryGap(long Ticks, long ReadGap, long PreviousDelay, long Delay,
    long Offset, int Length);

// The clock starts at the return of a native read, not at electrical arrival.
// Use the same two chunks for the largest observed delivery gap and its parts.
internal sealed class SerialRxTiming
{
    private const int Capacity = 512;
    private readonly long[] _delays = new long[Capacity];
    private int _index, _count;
    private long _expectedOffset;
    private long _txStart, _previousRead, _previousDelay, _firstDelay = -1;
    private SerialDeliveryGap _maximum;
    private uint _driverPeak, _driverCapacity;

    internal (uint Peak, uint Capacity) DriverQueue =>
        (Volatile.Read(ref _driverPeak), Volatile.Read(ref _driverCapacity));

    internal void ObserveDriverQueue(uint queued, uint capacity)
    {
        if (_driverCapacity != capacity) Volatile.Write(ref _driverCapacity, capacity);
        uint seen = Volatile.Read(ref _driverPeak);
        while (queued > seen)
        {
            uint previous = Interlocked.CompareExchange(ref _driverPeak, queued, seen);
            if (previous == seen) return;
            seen = previous;
        }
    }

    internal void MarkTxStart(long timestamp) => Volatile.Write(ref _txStart, timestamp);

    // Freeze the TX association on the RX producer. A later TX can start
    // while an earlier chunk is waiting in the parser queue.
    internal long CaptureTxStart(long read)
    {
        long tx = Volatile.Read(ref _txStart);
        return tx > 0 && tx <= read && Interlocked.CompareExchange(ref _txStart, 0, tx) == tx ? tx : 0;
    }

    internal void Dequeued(ReceivedByteChunk chunk) =>
        Observe(chunk.ReceivedTimestamp, Stopwatch.GetTimestamp(), chunk.StreamOffset ?? 0, chunk.Length, chunk.TxStart);

    internal void Observe(long read, long now, long offset, int length, long tx)
    {
        long delay = now - read;
        if (read <= 0 || delay < 0) return;
        lock (_delays)
        {
            if (tx > 0 && tx <= read)
            {
                // Unsolicited data can also follow TX. Do not claim protocol RTT.
                _firstDelay = read - tx;
            }
            else if (_previousRead != 0 && read >= _previousRead && offset == _expectedOffset)
            {
                long readGap = read - _previousRead;
                long gap = readGap + delay - _previousDelay;
                if (gap > _maximum.Ticks)
                    _maximum = new(gap, readGap, _previousDelay, delay, offset, length);
            }
            _expectedOffset = offset + length;
            _previousRead = read;
            _previousDelay = delay;
            _delays[_index] = delay;
            _index = (_index + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    // Sorting is deliberately confined to a user-requested status copy.
    internal (long FirstDelay, long[] Delays, SerialDeliveryGap Max) Snapshot()
    {
        long first;
        long[] samples;
        SerialDeliveryGap max;
        lock (_delays)
        {
            first = _firstDelay;
            samples = _delays[.._count];
            max = _maximum;
        }
        Array.Sort(samples);
        return (first, samples, max);
    }
}

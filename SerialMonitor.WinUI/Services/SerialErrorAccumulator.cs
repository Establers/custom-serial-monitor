namespace SerialMonitor.WinUI.Services;

internal sealed class SerialErrorAccumulator
{
    // EV_RX80FULL is a pressure warning, sometimes raised even on tiny
    // USB CDC reads. CE_RXOVER and CE_OVERRUN both feed the overrun counter.
    internal static long IntegrityErrors(ISerialService serial) =>
        serial.SerialFrameErrorCount + serial.SerialParityErrorCount + serial.SerialOverrunErrorCount;

    private readonly object _gate = new();
    private long _frameCount;
    private long _parityCount;
    private long _overrunCount;
    private long _rxOverCount;
    private string _lastSummary = "(none)";

    public long FrameCount => Interlocked.Read(ref _frameCount);

    public long ParityCount => Interlocked.Read(ref _parityCount);

    public long OverrunCount => Interlocked.Read(ref _overrunCount);

    public long RxOverCount => Interlocked.Read(ref _rxOverCount);

    public string LastSummary
    {
        get
        {
            lock (_gate)
            {
                return _lastSummary;
            }
        }
    }

    public void Record(
        SerialLineError error,
        DateTimeOffset observedAt,
        long receivedByteCount,
        long receivedChunkCount)
    {
        if ((error & SerialLineError.Frame) != 0)
        {
            Interlocked.Increment(ref _frameCount);
        }

        if ((error & SerialLineError.RXParity) != 0)
        {
            Interlocked.Increment(ref _parityCount);
        }

        if ((error & SerialLineError.Overrun) != 0)
        {
            Interlocked.Increment(ref _overrunCount);
        }

        if ((error & SerialLineError.RXOver) != 0)
        {
            Interlocked.Increment(ref _rxOverCount);
        }

        lock (_gate)
        {
            _lastSummary =
                $"Driver-reported {error} at {observedAt:yyyy-MM-dd HH:mm:ss.fff} " +
                $"(RX {receivedByteCount:N0} bytes / {receivedChunkCount:N0} chunks)";
        }
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _frameCount, 0);
        Interlocked.Exchange(ref _parityCount, 0);
        Interlocked.Exchange(ref _overrunCount, 0);
        Interlocked.Exchange(ref _rxOverCount, 0);
        lock (_gate)
        {
            _lastSummary = "(none)";
        }
    }
}

using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal interface ISerialPortIo : IDisposable
{
    void Open();
    void Close();
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);
}

internal interface IBridgePort : ISerialPortIo
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

// One transport belongs to one receive generation. The service owns the RX
// worker, admission of writes and retirement after outstanding I/O completes.
internal interface ISerialTransport : ISerialPortIo
{
    event Action<ISerialTransport, SerialLineError>? LineError;
    int BaudRate { get; }
    int BytesToWrite { get; }
    long LastWriteCompletedTimestamp { get; }
    long LastResponseFenceTimestamp => LastWriteCompletedTimestamp;
    ValueTask WriteSessionAsync(ReadOnlyMemory<byte> buffer, CancellationToken token, SerialWriteSources sources);
    NativeReadCompletion ReadNativeCompletion(CancellationToken cancellationToken);
    int ReadOpenPortBaudRate();
    void WriteOpenPortBaudRate(int baudRate);
    void WriteOpenPortBaudRate(int baudRate, SerialChangeGuard change)
    {
        change.BeginWrite();
        WriteOpenPortBaudRate(baudRate);
    }
    ISerialControlLinePort CreateControlLinePort();
}

[Flags]
internal enum SerialLineError
{
    None = 0,
    Frame = 1,
    RXParity = 2,
    Overrun = 4,
    RXOver = 8,
    TXFull = 16,
    Break = 32
}

// Borrowed until the next read on the same worker.
internal readonly record struct NativeReadCompletion(
    ReadOnlyMemory<byte> Bytes,
    long CompletedTimestamp,
    bool EndsAtNativeIdleBoundary,
    bool BoundarySuppressedByLineError,
    NativeReadProgress? Progress = null,
    long FirstObserved = 0,
    long TxStart = 0,
    long BacklogSince = 0,
    long BufferedAt = 0,
    HexBoundaryRisk BoundaryRisk = HexBoundaryRisk.None)
{
    internal static NativeReadCompletion FromRead(ReadOnlyMemory<byte> buffer, int count, long timestamp,
        bool interval, bool lineError, NativeReadProgress? progress = null, long txStart = 0, long firstObserved = 0,
        long backlogSince = 0, long bufferedAt = 0, HexBoundaryRisk boundaryRisk = HexBoundaryRisk.None)
    {
        var shortRead = interval && count < buffer.Length;
        return new(buffer[..count], timestamp, shortRead && !lineError, shortRead && lineError,
            progress, firstObserved > 0 ? firstObserved : progress?.Started ?? 0, txStart, backlogSince, bufferedAt, boundaryRisk);
    }
}

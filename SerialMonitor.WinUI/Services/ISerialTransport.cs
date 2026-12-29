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
    NativeReadCompletion ReadNativeCompletion(CancellationToken cancellationToken);
    int ReadOpenPortBaudRate();
    void WriteOpenPortBaudRate(int baudRate);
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

internal readonly record struct NativeReadCompletion(
    byte[] Bytes,
    long CompletedTimestamp,
    bool EndsAtNativeIdleBoundary,
    bool BoundarySuppressedByLineError);

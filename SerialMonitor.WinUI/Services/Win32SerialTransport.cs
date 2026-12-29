using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal sealed class Win32SerialTransport(SerialSettings settings, SerialReceiveOptions options)
    : ISerialTransport, IBridgePort
{
    private readonly string _port = settings.PortName;
    private readonly SerialPortConfiguration _configuration = SerialPortConfiguration.FromSettings(settings);
    private readonly SerialReceiveOptions _options = options.Normalize();
    private readonly ManualResetEvent _readDone = new(false);
    private readonly ManualResetEvent _writeDone = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private readonly byte[] _buffer = new byte[64 * 1024];
    private SafeFileHandle? _handle;
    private WindowsSerialControlLines? _control;
    private int _lineError;
    private int _closed;

    public event Action<ISerialTransport, SerialLineError>? LineError;
    public int BaudRate { get; private set; }
    public int BytesToWrite => checked((int)ReadStatus().OutQueue);
    private SafeFileHandle Handle => _handle ?? throw new InvalidOperationException("Serial port is not open.");
    private WindowsSerialControlLines Control => _control ?? throw new InvalidOperationException("Serial port is not open.");

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_closed != 0, this);
        if (_handle is not null) throw new InvalidOperationException("Serial port is already open.");
        _configuration.Validate();
        _handle = Win32SerialIo.Open(_port);
        try
        {
            Win32SerialIo.Initialize(_handle, _options);
            _control = new WindowsSerialControlLines(_handle);
            BaudRate = _control.Configure(_configuration, initialize: true).BaudRate;
        }
        catch
        {
            Close();
            throw;
        }
    }

    public ISerialControlLinePort CreateControlLinePort() => Control;
    public int ReadOpenPortBaudRate() => Control.ReadBaudRate();
    public void WriteOpenPortBaudRate(int baudRate) => Control.WriteBaudRate(baudRate);

    public NativeReadCompletion ReadNativeCompletion(CancellationToken cancellationToken)
    {
        lock (_readDone)
        {
            int count = Read(_buffer, cancellationToken, out long timestamp);
            var error = Interlocked.Exchange(ref _lineError, 0) != 0;
            var shortRead = _options.UseNativeIdleTimeout && count < _buffer.Length;
            return new NativeReadCompletion(_buffer.AsSpan(0, count).ToArray(), timestamp,
                shortRead && !error, shortRead && error);
        }
    }

    // The bridge runs a dedicated reader and owns its own bounded buffer.
    ValueTask<int> IBridgePort.ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        lock (_readDone) return new(Read(buffer.Span, cancellationToken, out _));
    }

    private int Read(Span<byte> buffer, CancellationToken token, out long timestamp)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            // Drain already queued bytes before waiting for the next RX edge.
            // Terminal mode uses immediate reads, so an idle port must not spin.
            if (ReadStatus().InQueue == 0)
            {
                uint events = Win32SerialIo.WaitForData(Handle, _readDone, _stop, token);
                if (events == 0) throw new IOException("Serial event monitoring stopped.");
                if ((events & Win32SerialIo.Rx80Full) != 0) Report(SerialLineError.RXOver);
                if ((events & Win32SerialIo.RxChar) == 0) continue;
            }
            int count = Win32SerialIo.Read(Handle, buffer, _readDone, _stop, token);
            timestamp = Stopwatch.GetTimestamp();
            if (count == 0) continue;
            // A line error can also complete a short native interval read.
            if (_options.UseNativeIdleTimeout) ReadStatus();
            return count;
        }
    }

    private Win32SerialIo.CommStatus ReadStatus()
    {
        var status = Win32SerialIo.Status(Handle, out var errors);
        if (errors != 0) Report(DecodeErrors(errors));
        return status;
    }

    internal static SerialLineError DecodeErrors(uint errors)
    {
        var result = SerialLineError.None;
        // Both CE_RXOVER and CE_OVERRUN indicate actual loss. Only EV_RX80FULL
        // is the early warning represented by RXOver in the existing counters.
        if ((errors & 0x0003) != 0) result |= SerialLineError.Overrun;
        if ((errors & 0x0004) != 0) result |= SerialLineError.RXParity;
        if ((errors & 0x0008) != 0) result |= SerialLineError.Frame;
        if ((errors & 0x0010) != 0) result |= SerialLineError.Break;
        if ((errors & 0x0100) != 0) result |= SerialLineError.TXFull;
        return result;
    }

    private void Report(SerialLineError error)
    {
        if (error == SerialLineError.None) return;
        if ((error & (SerialLineError.Frame | SerialLineError.RXParity | SerialLineError.Overrun | SerialLineError.Break)) != 0)
            Interlocked.Exchange(ref _lineError, 1);
        LineError?.Invoke(this, error);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
        new(Task.Run(() => Write(buffer.Span, cancellationToken), cancellationToken));

    private void Write(ReadOnlySpan<byte> buffer, CancellationToken token)
    {
        lock (_writeDone)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            // Keep each request below half a second of wire time at up to
            // twelve bits per character. Each driver write has a 1 s timeout.
            int limit = Math.Clamp(ReadOpenPortBaudRate() / 24, 1, 64 * 1024);
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
                int size = Math.Min(buffer.Length, limit);
                int written = Win32SerialIo.Write(Handle, buffer[..size], _writeDone, _stop, token);
                if (written != size)
                {
                    // A canceled driver write may also complete as a short
                    // success. Never retry a possibly transmitted prefix.
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException($"Serial write timed out ({written}/{size} bytes).");
                }
                buffer = buffer[size..];
            }
        }
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Set();
        // Keep the handle and both events alive through GetOverlappedResult.
        lock (_readDone)
        lock (_writeDone)
        {
            _handle?.Dispose();
            _readDone.Dispose();
            _writeDone.Dispose();
            _stop.Dispose();
        }
    }
}

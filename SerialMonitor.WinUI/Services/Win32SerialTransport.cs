using System.Diagnostics;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.Core;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal sealed class Win32SerialTransport(SerialSettings settings, SerialReceiveOptions options,
    SemaphoreSlim? driverGate = null)
    : ISerialTransport, IBridgePort
{
    private readonly string _port = settings.PortName;
    private readonly SerialPortConfiguration _configuration = SerialPortConfiguration.FromSettings(settings);
    private readonly SerialReceiveOptions _options = options.Normalize();
    private readonly ManualResetEvent _readDone = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private byte[]? _buffer;
    private readonly NativeReadProgress? _progress = options.UseNativeIdleTimeout ? new() : null;
    private readonly ManualResetEvent _writeDone = new(false);
    private SerialWriteQueue? _tx;
    private WaitHandle[]? _readWaits;
    private CancellationToken _readToken;
    private bool _poll;
    private uint _receiveCapacity;
    private long _lastWarning;
    internal bool UsesPolling => _poll;
    private SafeFileHandle? _handle;
    private WindowsSerialControlLines? _control;
    private int _lineError;
    private int _closed;

    public event Action<ISerialTransport, SerialLineError>? LineError;
    public int BaudRate => Control.AppliedBaudRate;
    // The configuration owner holds driverGate. Later FIFO requests are
    // intentionally queued behind it and cannot count as driver backlog.
    public int BytesToWrite => checked((int)ReadStatus().OutQueue);
    internal int PendingBytes => _tx?.PendingBytes ?? 0;
    internal SerialPortConfiguration ReadConfiguration() => Control.ReadConfiguration();
    // With an interval timeout and continuous data the driver may wait
    // until the request is full. Limit this to the smaller of half the
    // interval and 50 ms of wire time (up to 12 bits per character).
    internal static int ReadLimit(int idleMs, int baudRate, int capacity) =>
        idleMs <= 0 ? capacity : Math.Clamp(baudRate * Math.Min(idleMs, 100) / 24_000, 1, capacity);

    internal static int ReadInterval(SerialReceiveOptions options) =>
        SerialReadTimingPolicy.Create(options.UseNativeIdleTimeout, options.IdleTimeoutMs).ReadIntervalTimeout;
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
            _poll = !Win32SerialIo.Initialize(_handle, ReadInterval(_options), out _receiveCapacity);
            _control = new WindowsSerialControlLines(_handle);
            _control.Configure(_configuration, initialize: true);
            _tx = new SerialWriteQueue(Write, driverGate);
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
            var buffer = _buffer ??= new byte[64 * 1024];
            int count = Read(buffer, cancellationToken, out long timestamp, out int requested);
            var error = Interlocked.Exchange(ref _lineError, 0) != 0;
            return NativeReadCompletion.FromRead(buffer.AsMemory(0, requested), count, timestamp,
                _options.UseNativeIdleTimeout, error, _progress);
        }
    }

    // The bridge runs a dedicated reader and owns its own bounded buffer.
    ValueTask<int> IBridgePort.ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        lock (_readDone) return new(Read(buffer.Span, cancellationToken, out _, out _));
    }

    private int Read(Span<byte> buffer, CancellationToken token, out long timestamp, out int requested)
    {
        if (_readWaits is null || _readToken != token)
        {
            _readToken = token;
            _readWaits = [_readDone, _stop, token.WaitHandle];
        }
        int delay = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            // Drain already queued bytes before waiting for the next RX edge.
            // Terminal mode uses immediate reads, so an idle port must not spin.
            if (ReadStatus().InQueue == 0)
            {
                if (_poll)
                {
                    // Some USB drivers reject overlapped WaitCommEvent.
                    // Poll only those ports and check status on every wake.
                    if (_stop.WaitOne(delay)) throw new IOException("Serial port closed during RX.");
                    delay = Math.Min(10, delay * 2);
                    continue;
                }
                uint events;
                try { events = Win32SerialIo.WaitForData(Handle, _readDone, _stop, token, _readWaits); }
                catch (Win32Exception ex) when (Win32SerialIo.Unsupported(ex.NativeErrorCode))
                {
                    _poll = true;
                    continue;
                }
                if (events == 0) throw new IOException("Serial event monitoring stopped.");
                if (_receiveCapacity == 0 && (events & Win32SerialIo.Rx80Full) != 0) ReportPressure();
                if ((events & Win32SerialIo.RxChar) == 0) continue;
                // A previously drained RX event can be stale. Do not mark
                // a continuation until at least one byte really is queued.
                if (_progress is not null && ReadStatus().InQueue == 0) continue;
            }
            // A live baud change can happen while WaitCommEvent is pending.
            _progress?.Begin(Stopwatch.GetTimestamp());
            requested = ReadLimit(_options.UseNativeIdleTimeout ? _options.IdleTimeoutMs : 0, BaudRate, buffer.Length);
            int count = Win32SerialIo.Read(Handle, buffer[..requested], _readDone, _stop, token, _readWaits);
            timestamp = Stopwatch.GetTimestamp();
            if (count == 0)
            {
                _progress?.Abandon();
                continue;
            }
            // A line error can also complete a short native interval read.
            if (_options.UseNativeIdleTimeout) ReadStatus();
            return count;
        }
    }

    private Win32SerialIo.CommStatus ReadStatus()
    {
        var status = Win32SerialIo.Status(Handle, out var errors);
        if (UnderPressure(status.InQueue, _receiveCapacity)) ReportPressure();
        if (errors != 0) Report(DecodeErrors(errors));
        return status;
    }

    internal static bool UnderPressure(uint queued, uint capacity) =>
        capacity != 0 && queued * 5UL >= capacity * 4UL;

    private void ReportPressure()
    {
        // Limit only diagnostic warnings. Actual CE_* errors always reach
        // the integrity counters, even in the same read as a warning.
        long now = Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref _lastWarning);
        if (previous != 0 && now - previous < Stopwatch.Frequency) return;
        if (Interlocked.CompareExchange(ref _lastWarning, now, previous) == previous)
            Report(SerialLineError.RXOver);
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
        (_tx ?? throw new InvalidOperationException("Serial port is not open.")).Enqueue(buffer, cancellationToken);

    private void Write(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        var buffer = payload.Span;
        // A single writer owns _writeDone. Allow slow links to drain between
        // chunks while leaving room for a stalled CTS/DSR or XOFF to recover.
        int limit = Math.Clamp(BaudRate / 12, 1, 64 * 1024);
        while (!buffer.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            int size = Math.Min(buffer.Length, limit);
            int written = Win32SerialIo.Write(Handle, buffer[..size], _writeDone, _stop, token);
            if (written != size)
            {
                token.ThrowIfCancellationRequested();
                throw new SerialWriteTimeoutException(payload.Length - buffer.Length + written, payload.Length);
            }
            buffer = buffer[size..];
        }
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Set();
        _tx?.Dispose();
        // Keep the handle and both events alive through GetOverlappedResult.
        lock (_readDone)
        {
            _handle?.Dispose();
            _readDone.Dispose();
            _writeDone.Dispose();
            _stop.Dispose();
        }
    }
}

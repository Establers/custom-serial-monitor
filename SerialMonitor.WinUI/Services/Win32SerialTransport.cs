using System.Diagnostics;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.Core;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal sealed class Win32SerialTransport(SerialSettings settings, SerialReceiveOptions options,
    SemaphoreSlim? driverGate = null, SerialTxLedger? ledger = null, long generation = 0, SerialRxTiming? timing = null)
    : ISerialTransport, IBridgePort
{
    private readonly string _port = settings.PortName;
    private readonly SerialPortConfiguration _configuration = SerialPortConfiguration.FromSettings(settings);
    private readonly SerialReceiveOptions _options = options.Normalize();
    private readonly ManualResetEvent _readDone = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private byte[]? _buffer;
    private NativeReadProgress? _progress = options.UseNativeIdleTimeout ? new() : null;
    private readonly ManualResetEvent _writeDone = new(false);
    private readonly Win32SerialIo.WriteClock _writeClock = new();
    private SerialWriteQueue? _tx;
    private Func<ReadOnlyMemory<byte>, CancellationToken, int>? _writePart;
    private WaitHandle[]? _readWaits;
    private CancellationToken _readToken;
    private bool _poll;
    private uint _receiveCapacity;
    private long _lastWarning;
    private long _lastWriteCompleted;
    private long _lastResponseFence;
    internal SerialResponseBoundary ResponseBoundary { get; } = new();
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
    public long LastWriteCompletedTimestamp => Volatile.Read(ref _lastWriteCompleted);
    public long LastResponseFenceTimestamp => Volatile.Read(ref _lastResponseFence);
    internal int PendingBytes => _tx?.PendingBytes ?? 0;
    internal SerialQueueSnapshot QueueSnapshot => _tx?.Snapshot() ?? default;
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
            _writePart = WritePart;
            _tx = new SerialWriteQueue(Write, driverGate, ledger, generation);
        }
        catch
        {
            Close();
            throw;
        }
    }

    internal void PrepareWriter() =>
        (_tx ?? throw new InvalidOperationException("Serial port is not open.")).PrepareWorker();

    public ISerialControlLinePort CreateControlLinePort() => Control;
    public int ReadOpenPortBaudRate() => Control.ReadBaudRate();
    public void WriteOpenPortBaudRate(int baudRate) => Control.WriteBaudRate(baudRate);
    public void WriteOpenPortBaudRate(int baudRate, SerialChangeGuard change) => Control.WriteBaudRate(baudRate, change);

    public NativeReadCompletion ReadNativeCompletion(CancellationToken cancellationToken)
    {
        lock (_readDone)
        {
            var buffer = _buffer ??= new byte[64 * 1024];
            return Read(buffer, cancellationToken);
        }
    }

    // The bridge runs a dedicated reader and owns its own bounded buffer.
    ValueTask<int> IBridgePort.ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        lock (_readDone) return new(Read(buffer, cancellationToken).Bytes.Length);
    }

    private NativeReadCompletion Read(Memory<byte> buffer, CancellationToken token)
    {
        try { return ReadCore(buffer, token); }
        catch
        {
            _progress?.Abandon();
            throw;
        }
    }

    private NativeReadCompletion ReadCore(Memory<byte> buffer, CancellationToken token)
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
            var emptyVersion = ResponseBoundary.Version;
            uint queued = ReadStatus().InQueue;
            bool buffered = queued != 0;
            var previous = _progress?.TakeFullRead(buffered) ?? default;
            var bufferedAt = previous.BufferedAt;
            if (!buffered)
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
            var firstObserved = _writeClock.BeginRead(_writeDone);
            _progress?.Begin(bufferedAt > 0 ? bufferedAt : firstObserved);
            int requested = ReadLimit(_options.UseNativeIdleTimeout ? _options.IdleTimeoutMs : 0, BaudRate, buffer.Length);
            // The lease can begin while WaitCommEvent is pending. Never use
            // the time the worker woke up as proof of an empty driver queue.
            long backlogSince = ResponseBoundary.BeginRead(buffered ? -1 : emptyVersion, ref requested);
            int count = 0;
            long timestamp;
            try
            {
                count = Win32SerialIo.Read(Handle, buffer.Span[..requested], _readDone, _stop, token, _readWaits);
                timestamp = Stopwatch.GetTimestamp();
            }
            finally { ResponseBoundary.FinishRead(count); }
            if (count == 0)
            {
                _progress?.Abandon();
                continue;
            }
            var txStart = timing?.CaptureTxStart(timestamp) ?? 0;
            // Each completed interval read owns a marker for its immediate
            // successor. A later read must not move that marker while an
            // earlier completion is still waiting for a capture subscriber.
            if (_progress is not null) _progress = new();
            // RX and CE_* can wake the same wait. Report loss before any
            // observer can consume the bytes, including in immediate mode.
            if (_options.UseNativeIdleTimeout || LineError is not null)
                ReadStatus(fullReadAt: count == requested && _progress is not null ? timestamp : 0);
            var error = Interlocked.Exchange(ref _lineError, 0) != 0;
            var risk = previous.Classify(firstObserved, queued, count, _options.IdleTimeoutMs);
            return NativeReadCompletion.FromRead(buffer[..requested], count, timestamp,
                _options.UseNativeIdleTimeout, error, _progress, txStart, firstObserved,
                backlogSince, bufferedAt, risk);
        }
    }

    private Win32SerialIo.CommStatus ReadStatus(long fullReadAt = 0)
    {
        var status = Win32SerialIo.Status(Handle, out var errors);
        // Record the driver sample before observers or publication can delay
        // the next read. This is a grouping hint only. Modbus still
        // checks the actual read observation and TX backlog independently.
        if (fullReadAt != 0)
            _progress!.ObserveFullRead(fullReadAt, Stopwatch.GetTimestamp(), status.InQueue);
        ObserveStatus(status, errors);
        return status;
    }

    private void SampleResponseQueue(SerialResponseBoundary response, bool completed, CancellationToken token)
    {
        Win32SerialIo.CommStatus status = default;
        uint errors = 0;
        try
        {
            lock (response)
            {
                status = Win32SerialIo.Status(Handle, out errors);
                if (response.WaitForRead(status.InQueue, token))
                {
                    status = Win32SerialIo.Status(Handle, out var nextErrors);
                    errors |= nextErrors;
                }
                response.Mark(status.InQueue, completed);
            }
        }
        finally { ObserveStatus(status, errors); }
    }

    private void ObserveStatus(Win32SerialIo.CommStatus status, uint errors)
    {
        timing?.ObserveDriverQueue(status.InQueue, _receiveCapacity);
        if (UnderPressure(status.InQueue, _receiveCapacity)) ReportPressure();
        if (errors != 0) Report(DecodeErrors(errors));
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
        WriteSessionAsync(buffer, cancellationToken, default);

    public ValueTask WriteSessionAsync(ReadOnlyMemory<byte> buffer, CancellationToken token, SerialWriteSources sources) =>
        (_tx ?? throw new InvalidOperationException("Serial port is not open.")).Enqueue(buffer, token, sources);

    private int WritePart(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        var response = ResponseBoundary;
        if (response.Tracking) SampleResponseQueue(response, completed: false, token);
        _tx!.CheckActiveCancellation();
        var written = Win32SerialIo.Write(Handle, bytes.Span, _writeDone, _stop, token,
            trackSubmission: true, clock: _writeClock);
        if (response.Tracking && written == bytes.Length &&
            (response.Verification || !_writeClock.Inline || Control.AppliedHandshake != SerialHandshakeMode.None))
        {
            // Preserve the successful write even if the independent check of
            // response freshness fails. The exchange must then fail closed.
            try { SampleResponseQueue(response, completed: true, token); }
            catch (Exception ex) when (ex is Win32Exception or OperationCanceledException) { response.Invalidate(ex); }
        }
        return written;
    }

    private void Write(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        // A single writer owns _writeDone. Allow slow links to drain between
        // chunks while leaving room for a stalled CTS/DSR or XOFF to recover.
        token.ThrowIfCancellationRequested();
        timing?.MarkTxStart(Stopwatch.GetTimestamp());
        try
        {
            WriteInParts(payload, Math.Clamp(BaudRate / 12, 1, 64 * 1024), _writePart!, token);
            var noFlow = Control.AppliedHandshake == SerialHandshakeMode.None;
            var boundary = _writeClock.Confirm(noFlow);
            var completion = ResponseBoundary.Tracking
                ? ResponseBoundary.CompletionBoundary(_writeClock.ConfirmedAt, noFlow && _writeClock.Inline) : 0;
            Volatile.Write(ref _lastResponseFence, completion != 0 ? completion : boundary);
            Volatile.Write(ref _lastWriteCompleted, completion != 0 ? completion : _writeClock.ConfirmedAt);
        }
        catch
        {
            _writeClock.Abort();
            timing?.MarkTxStart(0);
            throw;
        }
    }

    internal static void WriteInParts(ReadOnlyMemory<byte> payload, int limit,
        Func<ReadOnlyMemory<byte>, CancellationToken, int> write, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        int confirmed = 0;
        while (confirmed < payload.Length)
        {
            int size = Math.Min(payload.Length - confirmed, limit);
            int written;
            try
            {
                token.ThrowIfCancellationRequested();
                written = write(payload.Slice(confirmed, size), token);
            }
            catch (Win32SerialIo.UnconfirmedWriteException ex)
            {
                throw new SerialWriteInterruptedException(confirmed, payload.Length, true, ex.InnerException!);
            }
            catch (Exception ex) when (confirmed > 0)
            {
                throw new SerialWriteInterruptedException(confirmed, payload.Length, false, ex);
            }
            confirmed += written;
            if (written != size)
            {
                if (confirmed > 0 && token.IsCancellationRequested)
                    throw new SerialWriteInterruptedException(confirmed, payload.Length, false, new OperationCanceledException(token));
                token.ThrowIfCancellationRequested();
                throw new SerialWriteTimeoutException(confirmed, payload.Length);
            }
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

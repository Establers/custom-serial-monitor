using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed partial class BridgeLogProcessor : IBridgeLogProcessor
{
    private const int InputQueueCapacity = 512;
    private const int OutputQueueCapacity = 2_048;
    private const int MaxTerminalGroupBytes = 64 * 1024;
    internal const int MaxHexLogBytes = 256;
    private const int HexPreviewBytes = 64;
    private static readonly TimeSpan DefaultLogIdleTimeout = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan MaxLogLatency = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct Input(BridgeLogChunk? Chunk, DirectionFlush? Direction = null);
    private readonly Channel<Input> _input;
    private readonly Channel<LogLine> _output;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TimeSpan _logIdleTimeout;
    private readonly Task _worker;
    internal Func<ReceivedByteChunk, bool>? OrderInput { get; set; }
    internal volatile Func<LogLine, bool>? OrderedOutput;
    // Only markers waiting in the bounded parser queue are registered.
    // Once claimed, the single parser owns both the write and its completion.
    private readonly object _admissionGate = new();
    private readonly Dictionary<TaskCompletionSource, int> _admissions = new();
    private bool _orderingStopped;
    private Task _lastAdmission = Task.CompletedTask;
    private long _gapSource;
    private long _gapStream;
    private long _streamVersion = LogLine.NewStreamId();
    private long _discardBefore;
    private long _sequence;
    private DateTimeOffset _lastRead;
    private readonly record struct Continuation(long Stream, RuleReceipt? Receipt, LogRuleMatchMode Mode);
    private Continuation? _continuation;
    internal RuleReceiptSource? RuleSource { get; set; }
    private int _pendingInputChunkCount;
    private long _droppedInputChunkCount;
    private long _droppedInputByteCount;
    private long _droppedOutputLineCount;
    private long _emittedLineCount;
    private long _decodeErrorCount;
    private long _errorCount;
    private string? _lastError;
    private int _disposed;

    public BridgeLogProcessor(TimeSpan? terminalIdleTimeout = null)
        : this(terminalIdleTimeout, InputQueueCapacity, OutputQueueCapacity)
    {
    }

    internal BridgeLogProcessor(
        TimeSpan? terminalIdleTimeout,
        int inputQueueCapacity,
        int outputQueueCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputQueueCapacity);
        _logIdleTimeout = terminalIdleTimeout is { } timeout && timeout > TimeSpan.Zero
            ? timeout
            : DefaultLogIdleTimeout;
        _input = Channel.CreateBounded<Input>(new BoundedChannelOptions(inputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        _output = Channel.CreateBounded<LogLine>(new BoundedChannelOptions(outputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
        _worker = Task.Run(() => ProcessAsync(_cancellation.Token), CancellationToken.None);
    }

    public event EventHandler<string>? Error;

    public ChannelReader<LogLine> Logs => _output.Reader;

    public int PendingInputChunkCount => Volatile.Read(ref _pendingInputChunkCount);

    public long DroppedInputChunkCount => Interlocked.Read(ref _droppedInputChunkCount);

    public long DroppedInputByteCount => Interlocked.Read(ref _droppedInputByteCount);

    public long DroppedOutputLineCount => Interlocked.Read(ref _droppedOutputLineCount);

    public long DecodeErrorCount => Interlocked.Read(ref _decodeErrorCount);

    public long ErrorCount => Interlocked.Read(ref _errorCount);

    public string? LastError => Volatile.Read(ref _lastError);

    public void ResetStream()
    {
        lock (_admissionGate)
        {
            var version = LogLine.NewStreamId();
            Interlocked.Exchange(ref _discardBefore, version);
            Interlocked.Exchange(ref _streamVersion, version);
        }
    }

    public Task<long> FlushAsync(CancellationToken cancellationToken) =>
        FlushAsync(interleaved: false, cancellationToken);

    internal async Task<long> FlushAsync(bool interleaved, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FlushTimeout);
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new BridgeLogChunk([], RxDisplayMode.Terminal, RxEncodingMode.Utf8, 0, completion, Interleaved: interleaved);
        try
        {
            // At stop, the last virtual read may still be behind device RX in
            // the parser queue. Only lifecycle code waits for that admission.
            if (!interleaved) await Volatile.Read(ref _lastAdmission).WaitAsync(deadline.Token).ConfigureAwait(false);
            await _input.Writer.WriteAsync(new(request), deadline.Token).ConfigureAwait(false);
            return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Bridge log flush timed out.");
        }
    }

    public bool TryEnqueue(byte[] bytes, RxDisplayMode mode, RxEncodingMode terminalEncoding)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return bytes.Length == 0;
        }

        return TryObserve(bytes.ToArray(), mode, terminalEncoding, DateTimeOffset.Now);
    }

    // The bridge owns a stable array per read. The TX scheduler and the log
    // worker only read it. No decoding, callbacks to the UI, or I/O here.
    internal bool TryObserve(byte[] bytes, RxDisplayMode mode, RxEncodingMode encoding, DateTimeOffset receivedAt)
    {
        var order = OrderInput;
        var admission = order is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk = new BridgeLogChunk(bytes, mode, encoding, Interlocked.Read(ref _streamVersion),
            Receipt: RuleSource?.Capture(), ReceivedAt: receivedAt, Admission: admission);
        Interlocked.Increment(ref _pendingInputChunkCount);
        if (order is null)
        {
            if (_input.Writer.TryWrite(new(chunk))) return true;
        }
        else
        {
            var marker = new ReceivedByteChunk(bytes, 0, receivedAt: receivedAt) { External = chunk };
            lock (_admissionGate)
            {
                // OrderInput is the nonblocking TryWrite on the RX channel.
                if (!_orderingStopped && order(marker))
                {
                    _admissions.Add(admission!, bytes.Length);
                    Volatile.Write(ref _lastAdmission, admission!.Task);
                    return true;
                }
            }
        }

        RecordInputDrop(bytes.Length);
        return false;
    }

    internal void StartOrdering(ChannelWriter<LogLine> writer)
    {
        lock (_admissionGate)
        {
            // Retire partial groups left by a cancelled formatter handoff.
            // On first start, markers may already be present in the RX queue.
            if (_orderingStopped) ResetStream();
            // Publish the bound writer last. Never redirect a late call to
            // the current pipeline via a mutable field.
            OrderedOutput = writer.TryWrite;
            _orderingStopped = false;
        }
    }

    internal void StopOrdering()
    {
        // ProcessAsync has joined any in-flight AdmitAsync. A cancelled
        // parser can leave markers in its source or fail before handing one
        // off. Retire just those markers, never the formatter's own queue.
        lock (_admissionGate)
        {
            _orderingStopped = true;
            foreach (var (admission, length) in _admissions)
            {
                RecordInputDrop(length);
                admission.TrySetResult();
            }
            _admissions.Clear();
            Volatile.Write(ref _lastAdmission, Task.CompletedTask);
        }
    }

    internal async ValueTask AdmitAsync(BridgeLogChunk chunk, CancellationToken token)
    {
        lock (_admissionGate)
        {
            if (!_admissions.Remove(chunk.Admission!)) return;
        }
        try
        {
            await _input.Writer.WriteAsync(new(chunk), token).ConfigureAwait(false);
        }
        catch
        {
            RecordInputDrop(chunk.Bytes.Length);
            throw;
        }
        finally { chunk.Admission!.TrySetResult(); }
    }

    private void RecordInputDrop(int length)
    {
        Interlocked.Decrement(ref _pendingInputChunkCount);
        // A refused input is a gap *after* all admitted data. Retire the
        // suffix at the next admitted chunk, without losing the backlog.
        lock (_admissionGate) Interlocked.Exchange(ref _streamVersion, LogLine.NewStreamId());
        CountInputDrop(length);
    }

    private void CountInputDrop(int length)
    {
        Interlocked.Increment(ref _droppedInputChunkCount);
        Interlocked.Add(ref _droppedInputByteCount, length);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopOrdering();
        _input.Writer.TryComplete();
        try
        {
            await _worker.WaitAsync(FlushTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _cancellation.Cancel();
            ReportError("Bridge log shutdown timed out.");
            throw;
        }
        finally
        {
            _output.Writer.TryComplete();
            _cancellation.Dispose();
        }
    }

    private async Task ProcessAsync(CancellationToken cancellationToken)
    {
        TerminalGroup? pendingTerminal = null;
        HexGroup? pendingHex = null;
        try
        {
            while (await _input.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_input.Reader.TryRead(out var input))
                {
                    var chunk = input.Chunk;
                    if (chunk is null || chunk.FlushCompletion is not null)
                    {
                        try
                        {
                            var interleaved = input.Direction is not null || chunk!.Interleaved;
                            DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                            // Expose bytes now without inventing a frame boundary
                            // merely because the other side also sent data.
                            FlushTerminalGroup(ref pendingTerminal, endStream: !interleaved, continues: interleaved);
                            FlushHexGroup(ref pendingHex, continues: interleaved);
                            if (!interleaved) FinishContinuation();
                            input.Direction?.Complete(null);
                            chunk?.FlushCompletion?.TrySetResult(Interlocked.Read(ref _emittedLineCount));
                        }
                        catch (Exception ex)
                        {
                            pendingTerminal = null;
                            pendingHex = null;
                            ResetStream();
                            input.Direction?.Complete(ex);
                            chunk?.FlushCompletion?.TrySetException(ex);
                            ReportError($"Bridge log flush failed: {ex.Message}");
                        }
                        continue;
                    }

                    Interlocked.Decrement(ref _pendingInputChunkCount);
                    try
                    {
                        ProcessChunk(chunk, ref pendingTerminal, ref pendingHex);
                    }
                    catch (Exception ex)
                    {
                        pendingTerminal = null;
                        pendingHex = null;
                        ResetStream();
                        ReportError($"Bridge log chunk failed: {ex.Message}");
                    }
                }

                DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                if (pendingHex is null && (pendingTerminal?.RawBytes.Count ?? 0) == 0 && _continuation is null)
                {
                    continue;
                }

                var remainingLatency = pendingHex?.RemainingLatency(MaxLogLatency)
                    ?? pendingTerminal?.RemainingLatency(MaxLogLatency)
                    ?? _logIdleTimeout;
                var flushDelay = Min(_logIdleTimeout, remainingLatency);
                // Cancel the losing wait, including after a decoder-only
                // flush. An idle port must not accumulate channel waiters.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(flushDelay);
                try { await _input.Reader.WaitToReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                    FlushTerminalGroup(ref pendingTerminal);
                    FlushHexGroup(ref pendingHex);
                    FinishContinuation();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportError($"Bridge log processor failed: {ex.Message}");
        }
        finally
        {
            try
            {
                DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                FlushTerminalGroup(ref pendingTerminal, endStream: true);
                FlushHexGroup(ref pendingHex);
                FinishContinuation();
            }
            catch (Exception ex)
            {
                ReportError($"Bridge log final flush failed: {ex.Message}");
            }

            _input.Writer.TryComplete();
            while (_input.Reader.TryRead(out var input))
            {
                if (input.Chunk is not { } remaining)
                {
                    input.Direction!.Complete(new InvalidOperationException("Bridge log processor stopped before flushing."));
                }
                else if (remaining.FlushCompletion is { } completion)
                {
                    completion.TrySetException(new InvalidOperationException("Bridge log processor stopped before flushing."));
                }
                else
                {
                    Interlocked.Decrement(ref _pendingInputChunkCount);
                    Interlocked.Increment(ref _droppedInputChunkCount);
                    Interlocked.Add(ref _droppedInputByteCount, remaining.Bytes.Length);
                }
            }
            _output.Writer.TryComplete();
        }
    }

    private bool DiscardRetiredInput(BridgeLogChunk chunk, int offset)
    {
        if (chunk.StreamVersion >= Interlocked.Read(ref _discardBefore)) return false;
        if (offset < chunk.Bytes.Length) CountInputDrop(chunk.Bytes.Length - offset);
        return true;
    }

    private void ProcessChunk(
        BridgeLogChunk chunk,
        ref TerminalGroup? pendingTerminal,
        ref HexGroup? pendingHex)
    {
        if (DiscardRetiredInput(chunk, 0)) return;
        var mode = chunk.Mode == RxDisplayMode.Hex ? RxDisplayMode.Hex : RxDisplayMode.Terminal;
        var idle = chunk.ReceivedAt - _lastRead >= _logIdleTimeout;
        if (pendingTerminal is not null && (pendingTerminal.StreamVersion != chunk.StreamVersion || idle))
            FlushTerminalGroup(ref pendingTerminal, endStream: pendingTerminal.StreamVersion != chunk.StreamVersion);
        if (pendingHex is not null && (pendingHex.StreamVersion != chunk.StreamVersion || idle))
            FlushHexGroup(ref pendingHex);
        if (_continuation is { } open && (idle || open.Stream != chunk.StreamVersion ||
            (open.Mode == LogRuleMatchMode.Hex) != (mode == RxDisplayMode.Hex) ||
            open.Receipt is not null && !open.Receipt.Continues(chunk.Receipt)))
            FinishContinuation();
        _lastRead = chunk.ReceivedAt;

        // Finish admitted bytes under their old rules. A palette change
        // alone must not split a keyword or discard a queued bridge record.
        if (pendingTerminal?.Receipt is { } terminalReceipt && !terminalReceipt.Continues(chunk.Receipt))
            FlushTerminalGroup(ref pendingTerminal, endStream: true);
        if (pendingHex?.Receipt is { } hexReceipt && !hexReceipt.Continues(chunk.Receipt))
            FlushHexGroup(ref pendingHex);

        if (mode == RxDisplayMode.Hex)
        {
            FlushTerminalGroup(ref pendingTerminal, endStream: true);
            AppendHexBytes(chunk, ref pendingHex);
            return;
        }

        FlushHexGroup(ref pendingHex);
        var encoding = NormalizeTerminalEncoding(chunk.TerminalEncoding);
        if (pendingTerminal is null ||
            pendingTerminal.Encoding != encoding)
        {
            FlushTerminalGroup(ref pendingTerminal, endStream: true);
            pendingTerminal = new TerminalGroup(encoding, chunk.StreamVersion, chunk.Receipt);
        }

        var terminal = pendingTerminal;
        var offset = 0;
        while (offset < chunk.Bytes.Length)
        {
            var available = MaxTerminalGroupBytes - terminal.RawBytes.Count;
            if (available == 0)
            {
                FlushTerminalGroup(ref pendingTerminal, continues: true);
                if (DiscardRetiredInput(chunk, offset)) return;
                available = MaxTerminalGroupBytes;
            }

            var count = Math.Min(available, chunk.Bytes.Length - offset);
            var segment = chunk.Bytes.AsSpan(offset, count);
            // A driver read can contain many complete requests. Keep the
            // delimiters in RawBytes, and match each decoded line separately.
            var newline = segment.IndexOf((byte)'\n');
            if (newline >= 0)
            {
                count = newline + 1;
                segment = segment[..count];
            }
            // The decoder survives display flushes, but each nonempty group gets
            // its own deadline so continuous Terminal RX cannot wait for 64 KiB.
            if (terminal.RawBytes.Count == 0)
            {
                terminal.StartedTimestamp = Stopwatch.GetTimestamp();
                terminal.Receipt = chunk.Receipt;
                terminal.ReceivedAt = chunk.ReceivedAt;
            }
            terminal.RawBytes.AddRange(segment);
            var decoded = terminal.Decoder.Decode(segment, flush: false);
            terminal.Text.Append(decoded.Text);
            if (decoded.HadError)
            {
                Interlocked.Increment(ref _decodeErrorCount);
            }

            offset += count;
            if (newline >= 0)
            {
                FlushTerminalGroup(ref pendingTerminal);
                if (DiscardRetiredInput(chunk, offset)) return;
            }
        }
    }

    private void AppendHexBytes(BridgeLogChunk chunk, ref HexGroup? pendingHex)
    {
        pendingHex ??= new HexGroup(chunk.StreamVersion, chunk.Receipt, chunk.ReceivedAt);
        var offset = 0;
        while (offset < chunk.Bytes.Length)
        {
            var available = MaxHexLogBytes - pendingHex.RawBytes.Count;
            if (available == 0)
            {
                FlushHexGroup(ref pendingHex, continues: true);
                if (DiscardRetiredInput(chunk, offset)) return;

                pendingHex = new HexGroup(chunk.StreamVersion, chunk.Receipt, chunk.ReceivedAt);
                available = MaxHexLogBytes;
            }

            var count = Math.Min(available, chunk.Bytes.Length - offset);
            pendingHex.Append(chunk.Bytes.AsSpan(offset, count), chunk.ReceivedAt);
            offset += count;
        }
    }

    private void FlushTerminalGroup(ref TerminalGroup? pendingTerminal, bool endStream = false, bool continues = false)
    {
        if (pendingTerminal is null)
        {
            return;
        }

        var group = pendingTerminal;
        if (endStream)
        {
            pendingTerminal = null;
            var final = group.Decoder.Decode(ReadOnlySpan<byte>.Empty, flush: true);
            group.Text.Append(final.Text);
            if (final.HadError)
            {
                Interlocked.Increment(ref _decodeErrorCount);
            }
        }

        if (group.RawBytes.Count == 0 && group.Text.Length == 0)
        {
            return;
        }

        if (group.Text.Length > 0 && group.Text[^1] is '\r' or '\n') continues = false;
        var decodedText = group.Text.ToString().TrimEnd('\r', '\n');
        var displayText = EscapeControlCharacters(decodedText);
        var accepted = Emit(new LogLine(
            group.ReceivedAt,
            LogDirection.Rx,
            decodedText,
            group.RawBytes.ToArray(),
            sequenceNumber: ++_sequence,
            isPartialRxSegment: continues,
            displayText: displayText,
            contentMode: LogRuleMatchMode.Terminal).OnStream(group.StreamVersion, group.Receipt, external: true));
        // Don't combine the missing bytes of a dropped UTF-8/CP949
        // character with a later segment that made it to the log.
        if (!accepted && !endStream) group.Decoder.Decode(ReadOnlySpan<byte>.Empty, flush: true);
        // Idle/size/latency limits delimit display records, not the encoded byte stream.
        group.RawBytes.Clear();
        group.Text.Clear();
    }

    private void EmitHexLine(byte[] bytes, HexGroup group, bool continues)
    {
        var visibleLength = Math.Min(bytes.Length, HexPreviewBytes);
        var builder = new StringBuilder(visibleLength * 3 + 32);
        for (var index = 0; index < visibleLength; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            builder.Append(bytes[index].ToString("X2", CultureInfo.InvariantCulture));
        }

        if (bytes.Length > visibleLength)
        {
            builder.Append($" … (+{bytes.Length - visibleLength:N0} bytes)");
        }

        var line = new LogLine(group.ReceivedAt, LogDirection.Rx, builder.ToString(), bytes,
            sequenceNumber: ++_sequence, isPartialRxSegment: continues,
            contentMode: LogRuleMatchMode.Hex, fileText: HexFormatter.Format(bytes))
        {
            HexReads = group.Reads?.ToArray()
        };
        Emit(line.OnStream(group.StreamVersion, group.Receipt, external: true));
    }

    private void FlushHexGroup(ref HexGroup? pendingHex, bool continues = false)
    {
        if (pendingHex is null)
        {
            return;
        }

        var group = pendingHex;
        var bytes = group.RawBytes.ToArray();
        pendingHex = null;
        if (bytes.Length > 0)
        {
            EmitHexLine(bytes, group, continues);
        }
    }

    private void FinishContinuation()
    {
        if (_continuation is not { } open) return;
        _continuation = null;
        Emit(LogLine.RxPartialTerminator(++_sequence, _lastRead).OnStream(open.Stream, open.Receipt, external: true));
    }

    private bool Emit(LogLine line)
    {
        // Keep input versions intact. A full sink breaks rule continuity
        // at this line, but later records in this same read or queue remain valid.
        var source = line.RxStreamId;
        if (source == _gapSource) line.OnStream(_gapStream, line.Receipt, external: true);
        var sink = OrderedOutput;
        // Reset may race formatting or the flush of an earlier partial group.
        if (source >= Interlocked.Read(ref _discardBefore) &&
            (sink?.Invoke(line) ?? _output.Writer.TryWrite(line)))
        {
            _continuation = line.IsPartialRxSegment
                ? new Continuation(source, line.Receipt, line.ContentMode) : null;
            Interlocked.Increment(ref _emittedLineCount);
            return true;
        }

        _continuation = null;
        _gapSource = source;
        _gapStream = LogLine.NewStreamId();
        Interlocked.Increment(ref _droppedOutputLineCount);
        return false;
    }

    private void DiscardStaleGroups(ref TerminalGroup? pendingTerminal, ref HexGroup? pendingHex)
    {
        var currentVersion = Interlocked.Read(ref _discardBefore);
        if (_continuation?.Stream < currentVersion) _continuation = null;
        if (pendingTerminal is not null && pendingTerminal.StreamVersion < currentVersion)
        {
            if (pendingTerminal.RawBytes.Count > 0) Interlocked.Increment(ref _droppedOutputLineCount);
            pendingTerminal = null;
        }

        if (pendingHex is not null && pendingHex.StreamVersion < currentVersion)
        {
            if (pendingHex.RawBytes.Count > 0) Interlocked.Increment(ref _droppedOutputLineCount);
            pendingHex = null;
        }
    }

    private void ReportError(string message)
    {
        Volatile.Write(ref _lastError, message);
        Interlocked.Increment(ref _errorCount);
        try
        {
            Error?.Invoke(this, message);
        }
        catch
        {
        }
    }

    private static RxEncodingMode NormalizeTerminalEncoding(RxEncodingMode mode)
    {
        return mode switch
        {
            RxEncodingMode.Ascii => RxEncodingMode.Ascii,
            RxEncodingMode.Cp949 => RxEncodingMode.Cp949,
            _ => RxEncodingMode.Utf8
        };
    }

    private static string EscapeControlCharacters(string value)
    {
        return value
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\0", "\\0", StringComparison.Ordinal);
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    private sealed class TerminalGroup
    {
        public TerminalGroup(RxEncodingMode encoding, long streamVersion, RuleReceipt? receipt)
        {
            Receipt = receipt;
            Encoding = encoding;
            StreamVersion = streamVersion;
            Decoder = new StreamingEncodingDecoder(encoding);
        }

        public RxEncodingMode Encoding { get; }
        public RuleReceipt? Receipt { get; set; }

        public long StreamVersion { get; }

        public StreamingEncodingDecoder Decoder { get; }

        public List<byte> RawBytes { get; } = new();

        public StringBuilder Text { get; } = new();

        public DateTimeOffset ReceivedAt { get; set; }
        public long StartedTimestamp { get; set; }

        public TimeSpan RemainingLatency(TimeSpan maximumLatency)
        {
            if (RawBytes.Count == 0) return maximumLatency;
            var remaining = maximumLatency - Stopwatch.GetElapsedTime(StartedTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    private sealed class HexGroup
    {
        public HexGroup(long streamVersion, RuleReceipt? receipt, DateTimeOffset receivedAt)
        {
            ReceivedAt = receivedAt;
            Receipt = receipt;
            StreamVersion = streamVersion;
            StartedTimestamp = Stopwatch.GetTimestamp();
        }

        public long StreamVersion { get; }

        public DateTimeOffset ReceivedAt { get; }
        public long StartedTimestamp { get; }
        public RuleReceipt? Receipt { get; }

        public List<byte> RawBytes { get; } = new();
        internal List<HexRead>? Reads { get; private set; }

        public void Append(ReadOnlySpan<byte> bytes, DateTimeOffset receivedAt)
        {
            // Allocate only for a multi-read record. Each offset identifies
            // the clock of the final byte of a match, just as on device RX.
            if (RawBytes.Count != 0) Reads ??= [new HexRead(RawBytes.Count, ReceivedAt)];
            RawBytes.AddRange(bytes);
            Reads?.Add(new HexRead(RawBytes.Count, receivedAt));
        }

        public TimeSpan RemainingLatency(TimeSpan maximumLatency)
        {
            var remaining = maximumLatency - Stopwatch.GetElapsedTime(StartedTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
}

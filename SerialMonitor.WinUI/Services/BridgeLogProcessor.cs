using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class BridgeLogProcessor : IBridgeLogProcessor
{
    private const int InputQueueCapacity = 512;
    private const int OutputQueueCapacity = 2_048;
    private const int MaxTerminalGroupBytes = 64 * 1024;
    internal const int MaxHexLogBytes = 256;
    private const int HexPreviewBytes = 64;
    private static readonly TimeSpan DefaultLogIdleTimeout = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan MaxLogLatency = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(5);

    private readonly Channel<BridgeLogChunk> _input;
    private readonly Channel<LogLine> _output;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TimeSpan _logIdleTimeout;
    private readonly Task _worker;
    private long _streamVersion = LogLine.NewStreamId();
    private long _sequence;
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
        _input = Channel.CreateBounded<BridgeLogChunk>(new BoundedChannelOptions(inputQueueCapacity)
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
        Interlocked.Exchange(ref _streamVersion, LogLine.NewStreamId());
    }

    public async Task<long> FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FlushTimeout);
        var completion = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new BridgeLogChunk([], RxDisplayMode.Terminal, RxEncodingMode.Utf8, 0, completion);
        try
        {
            // Only lifecycle code waits on this ordered barrier. Forwarding
            // continues to use the non-blocking, bounded TryEnqueue path.
            await _input.Writer.WriteAsync(request, deadline.Token).ConfigureAwait(false);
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

        var snapshot = bytes.ToArray();
        var version = Interlocked.Read(ref _streamVersion);
        Interlocked.Increment(ref _pendingInputChunkCount);
        if (_input.Writer.TryWrite(new BridgeLogChunk(snapshot, mode, terminalEncoding, version,
            Receipt: RuleSource?.Capture())))
        {
            return true;
        }

        Interlocked.Decrement(ref _pendingInputChunkCount);
        ResetStream();
        Interlocked.Increment(ref _droppedInputChunkCount);
        Interlocked.Add(ref _droppedInputByteCount, snapshot.Length);
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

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
                while (_input.Reader.TryRead(out var chunk))
                {
                    if (chunk.FlushCompletion is { } completion)
                    {
                        try
                        {
                            DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                            FlushTerminalGroup(ref pendingTerminal, endStream: true);
                            FlushHexGroup(ref pendingHex);
                            completion.TrySetResult(Interlocked.Read(ref _emittedLineCount));
                        }
                        catch (Exception ex)
                        {
                            completion.TrySetException(ex);
                            pendingTerminal = null;
                            pendingHex = null;
                            ResetStream();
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
                if (pendingTerminal is null && pendingHex is null)
                {
                    continue;
                }

                var inputReady = _input.Reader.WaitToReadAsync(cancellationToken).AsTask();
                var remainingLatency = pendingHex?.RemainingLatency(MaxLogLatency)
                    ?? pendingTerminal?.RemainingLatency(MaxLogLatency)
                    ?? _logIdleTimeout;
                var flushDelay = Min(_logIdleTimeout, remainingLatency);
                var idle = Task.Delay(flushDelay, cancellationToken);
                if (await Task.WhenAny(inputReady, idle) == idle)
                {
                    DiscardStaleGroups(ref pendingTerminal, ref pendingHex);
                    FlushTerminalGroup(ref pendingTerminal);
                    FlushHexGroup(ref pendingHex);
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
            }
            catch (Exception ex)
            {
                ReportError($"Bridge log final flush failed: {ex.Message}");
            }

            _input.Writer.TryComplete();
            while (_input.Reader.TryRead(out var remaining))
            {
                if (remaining.FlushCompletion is { } completion)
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

    private void ProcessChunk(
        BridgeLogChunk chunk,
        ref TerminalGroup? pendingTerminal,
        ref HexGroup? pendingHex)
    {
        if (chunk.StreamVersion != Interlocked.Read(ref _streamVersion))
        {
            pendingTerminal = null;
            pendingHex = null;
            return;
        }

        if (pendingTerminal is not null && pendingTerminal.StreamVersion != chunk.StreamVersion)
        {
            pendingTerminal = null;
        }

        if (pendingHex is not null && pendingHex.StreamVersion != chunk.StreamVersion)
        {
            pendingHex = null;
        }

        // Finish admitted bytes under their old rules. A palette change
        // alone must not split a keyword or discard a queued bridge record.
        if (pendingTerminal?.Receipt is { } terminalReceipt && !terminalReceipt.Continues(chunk.Receipt))
            FlushTerminalGroup(ref pendingTerminal, endStream: true);
        if (pendingHex?.Receipt is { } hexReceipt && !hexReceipt.Continues(chunk.Receipt))
            FlushHexGroup(ref pendingHex);

        var mode = chunk.Mode == RxDisplayMode.Hex
            ? RxDisplayMode.Hex
            : RxDisplayMode.Terminal;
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
                if (chunk.StreamVersion != Interlocked.Read(ref _streamVersion))
                {
                    return;
                }
                available = MaxTerminalGroupBytes;
            }

            var count = Math.Min(available, chunk.Bytes.Length - offset);
            var segment = chunk.Bytes.AsSpan(offset, count);
            // The decoder survives display flushes, but each nonempty group gets
            // its own deadline so continuous Terminal RX cannot wait for 64 KiB.
            if (terminal.RawBytes.Count == 0)
            {
                terminal.StartedTimestamp = Stopwatch.GetTimestamp();
                terminal.Receipt = chunk.Receipt;
            }
            terminal.RawBytes.AddRange(segment);
            var decoded = terminal.Decoder.Decode(segment, flush: false);
            terminal.Text.Append(decoded.Text);
            if (decoded.HadError)
            {
                Interlocked.Increment(ref _decodeErrorCount);
            }

            offset += count;
        }
    }

    private void AppendHexBytes(BridgeLogChunk chunk, ref HexGroup? pendingHex)
    {
        pendingHex ??= new HexGroup(chunk.StreamVersion, chunk.Receipt);
        var offset = 0;
        while (offset < chunk.Bytes.Length)
        {
            var available = MaxHexLogBytes - pendingHex.RawBytes.Count;
            if (available == 0)
            {
                FlushHexGroup(ref pendingHex, continues: true);
                if (chunk.StreamVersion != Interlocked.Read(ref _streamVersion))
                {
                    return;
                }

                pendingHex = new HexGroup(chunk.StreamVersion, chunk.Receipt);
                available = MaxHexLogBytes;
            }

            var count = Math.Min(available, chunk.Bytes.Length - offset);
            pendingHex.RawBytes.AddRange(chunk.Bytes.AsSpan(offset, count));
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

        var decodedText = group.Text.ToString().TrimEnd('\r', '\n');
        var displayText = EscapeControlCharacters(decodedText);
        Emit(new LogLine(
            DateTimeOffset.Now,
            LogDirection.Rx,
            decodedText,
            group.RawBytes.ToArray(),
            sequenceNumber: ++_sequence,
            isPartialRxSegment: continues,
            displayText: displayText,
            contentMode: LogRuleMatchMode.Terminal).OnStream(group.StreamVersion, group.Receipt));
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

        Emit(LogLine.Rx(
            builder.ToString(),
            bytes,
            sequenceNumber: ++_sequence,
            isPartialRxSegment: continues,
            contentMode: LogRuleMatchMode.Hex,
            fileText: HexFormatter.Format(bytes)).OnStream(group.StreamVersion, group.Receipt));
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

    private void Emit(LogLine line)
    {
        if (_output.Writer.TryWrite(line))
        {
            Interlocked.Increment(ref _emittedLineCount);
        }
        else
        {
            // A producer that observes the drop must enqueue against the new stream.
            ResetStream();
            Interlocked.Increment(ref _droppedOutputLineCount);
        }
    }

    private void DiscardStaleGroups(ref TerminalGroup? pendingTerminal, ref HexGroup? pendingHex)
    {
        var currentVersion = Interlocked.Read(ref _streamVersion);
        if (pendingTerminal is not null && pendingTerminal.StreamVersion != currentVersion)
        {
            pendingTerminal = null;
        }

        if (pendingHex is not null && pendingHex.StreamVersion != currentVersion)
        {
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

    private sealed record BridgeLogChunk(
        byte[] Bytes,
        RxDisplayMode Mode,
        RxEncodingMode TerminalEncoding,
        long StreamVersion,
        TaskCompletionSource<long>? FlushCompletion = null,
        RuleReceipt? Receipt = null);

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
        public HexGroup(long streamVersion, RuleReceipt? receipt)
        {
            Receipt = receipt;
            StreamVersion = streamVersion;
            StartedTimestamp = Stopwatch.GetTimestamp();
        }

        public long StreamVersion { get; }

        public long StartedTimestamp { get; }
        public RuleReceipt? Receipt { get; }

        public List<byte> RawBytes { get; } = new();

        public TimeSpan RemainingLatency(TimeSpan maximumLatency)
        {
            var remaining = maximumLatency - Stopwatch.GetElapsedTime(StartedTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }
}

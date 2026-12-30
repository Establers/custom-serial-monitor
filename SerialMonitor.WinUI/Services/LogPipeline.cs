using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.Core;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class LogPipeline : ILogPipeline
{
    private const int RawBytePreviewLimit = 32;
    private const int PartialFlushThresholdBytes = 128;
    private const int HexStreamingSegmentBytes = 64 * 1024;
    private static readonly TimeSpan PartialFlushInterval = TimeSpan.FromMilliseconds(250);

    private readonly EncodingDecoder _decoder;
    // Worker-owned state, bounded by the encoding's incomplete-character buffer.
    // A UI partial flush is not an encoding boundary.
    private StreamingEncodingDecoder? _terminalDecoder;
    private Encoding? _hexTextEncoding;
    private DateTimeOffset? _terminalReceivedAt;
    private readonly LineParser _lineParser;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _displayConfigurationGate = new();
    private CancellationTokenSource _displayConfigurationChanged = new();
    private long _displayConfigurationVersion;
    private Channel<LogLine> _logs = CreateLogChannel();
    private BridgeLogProcessor? _bridgeLogs;
    private BridgeLogProcessor.DirectionFlush? _directionFlush;
    private bool _externalPending;

    internal void AttachBridgeLogs(BridgeLogProcessor logs) => _bridgeLogs = logs;

    // Only the parser waits on the formatter, once per direction change.
    // Both raw writers keep draining independently. The next device record
    // cannot pass a request whose idle timer has not fired yet.
    private ValueTask FinishExternalAsync(CancellationToken token)
    {
        _externalPending = false;
        return (_directionFlush ??= new BridgeLogProcessor.DirectionFlush(_bridgeLogs!, token)).WaitAsync();
    }
    private CancellationTokenSource? _pipelineCancellation;
    private Task? _pipelineTask;
    private long _parsedLineCount;
    private long _decodeErrorCount;
    private long _processedRxByteCount;
    private long _hexAcceptedByteCount;
    private long _hexEmittedByteCount;
    private long _sequenceNumber;
    private long _nextRxStreamOffset;
    private long _streamId;
    internal RuleReceiptSource? RuleSource { get; set; }
    private RuleReceipt? _receipt;
    private NativeReadProgress? _nativeProgress;
    private int _partialLineBufferLength;
    private int _lastRxChunkBytes;
    private long _lastRxChunkGapTicks = -1;
    private long _lastRxChunkTimestamp;
    private string _lastRxRawBytesHexPreview = string.Empty;
    private int _lastRxContainedTabByte;
    private int _lastRxContainedLiteralBackslashT;
    private int _lastRxChunkParsedLines;
    private int _maxRxChunkParsedLines;
    private int _lastRxChunkHadNewline;
    private int _noNewlineRxDetected;
    private int _maxPartialLineBufferLength;
    private long _partialRxFlushCount;
    private long _partialDuplicateSuppressionCount;
    private int _lastPartialFinalizedByNewline;
    private string _lastPartialRxFlushTimeText = "(none)";
    private readonly List<byte> _hexPendingBytes = new();
    private readonly List<HexRead> _hexPendingReads = new();
    private DateTimeOffset? _hexGroupReceivedAt;
    private int _configuredRxDisplayMode = (int)RxDisplayMode.Terminal;
    private int _hexGroupTimeoutMs = 10;
    private int _hexPendingByteCount;
    private int _hexCurrentGroupByteCount;
    private HexBoundaryRisk _hexGroupRisk;
    private int _lastHexGroupByteCount;
    private int _hexGroupOpen;
    private long _hexGroupFlushCount;
    private string _lastHexGroupFlushTimeText = "(none)";

    public LogPipeline(EncodingDecoder decoder, LineParser lineParser)
    {
        _decoder = decoder;
        _lineParser = lineParser;
    }

    public event EventHandler<string>? Error;

    public event EventHandler? StatusChanged;

    public ChannelReader<LogLine> Logs => _logs.Reader;

    public long ParsedLineCount => Interlocked.Read(ref _parsedLineCount);

    public long DecodeErrorCount => Interlocked.Read(ref _decodeErrorCount);

    public long ProcessedRxByteCount => Interlocked.Read(ref _processedRxByteCount);

    public long HexAcceptedByteCount => Interlocked.Read(ref _hexAcceptedByteCount);

    public long HexEmittedByteCount => Interlocked.Read(ref _hexEmittedByteCount);

    public int PartialLineBufferLength => Volatile.Read(ref _partialLineBufferLength);

    public int LastRxChunkBytes => Volatile.Read(ref _lastRxChunkBytes);

    public long LastRxChunkGapTicks => Volatile.Read(ref _lastRxChunkGapTicks);

    public string LastRxRawBytesHexPreview => _lastRxRawBytesHexPreview;

    public bool LastRxContainedTabByte => Volatile.Read(ref _lastRxContainedTabByte) != 0;

    public bool LastRxContainedLiteralBackslashT => Volatile.Read(ref _lastRxContainedLiteralBackslashT) != 0;

    public int LastRxChunkParsedLines => Volatile.Read(ref _lastRxChunkParsedLines);

    public int MaxRxChunkParsedLines => Volatile.Read(ref _maxRxChunkParsedLines);

    public bool LastRxChunkHadNewline => Volatile.Read(ref _lastRxChunkHadNewline) != 0;

    public bool NoNewlineRxDetected => Volatile.Read(ref _noNewlineRxDetected) != 0;

    public int MaxPartialLineBufferLength => Volatile.Read(ref _maxPartialLineBufferLength);

    public long PartialRxFlushCount => Interlocked.Read(ref _partialRxFlushCount);

    public long PartialDuplicateSuppressionCount => Interlocked.Read(ref _partialDuplicateSuppressionCount);

    public bool LastPartialFinalizedByNewline => Volatile.Read(ref _lastPartialFinalizedByNewline) != 0;

    public string LastPartialRxFlushTimeText => _lastPartialRxFlushTimeText;

    public int HexGroupTimeoutMs => Volatile.Read(ref _hexGroupTimeoutMs);

    public int HexPendingByteCount => Volatile.Read(ref _hexPendingByteCount);

    public int LastHexGroupByteCount => Volatile.Read(ref _lastHexGroupByteCount);

    public long HexGroupFlushCount => Interlocked.Read(ref _hexGroupFlushCount);

    public string LastHexGroupFlushTimeText => _lastHexGroupFlushTimeText;

    public void ConfigureRxDisplay(RxDisplayMode mode, int hexGroupTimeoutMs)
    {
        var normalizedMode = mode == RxDisplayMode.Hex
            ? RxDisplayMode.Hex
            : RxDisplayMode.Terminal;
        Volatile.Write(ref _configuredRxDisplayMode, (int)normalizedMode);
        Volatile.Write(ref _hexGroupTimeoutMs, Math.Clamp(hexGroupTimeoutMs, 1, 5_000));
        CancellationTokenSource previousSignal;
        lock (_displayConfigurationGate)
        {
            previousSignal = _displayConfigurationChanged;
            _displayConfigurationChanged = new CancellationTokenSource();
            _displayConfigurationVersion++;
        }

        try
        {
            previousSignal.Cancel();
        }
        finally
        {
            previousSignal.Dispose();
        }

        RaiseStatusChanged();
    }

    public async Task StartAsync(ChannelReader<ReceivedByteChunk> source, SerialSettings settings, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCurrentPipelineAsync(CancellationToken.None);
            _terminalDecoder = null;
            _hexTextEncoding = null;
            _terminalReceivedAt = null;
            _lineParser.Clear();
            _nextRxStreamOffset = 0;
            _streamId = LogLine.NewStreamId();
            _receipt = null;
            _hexPendingBytes.Clear();
            _hexPendingReads.Clear();
            _hexGroupReceivedAt = null;
            Volatile.Write(ref _hexPendingByteCount, 0);
            Volatile.Write(ref _hexCurrentGroupByteCount, 0);
            _hexGroupRisk = HexBoundaryRisk.None;
            Volatile.Write(ref _lastHexGroupByteCount, 0);
            Volatile.Write(ref _hexGroupOpen, 0);
            Interlocked.Exchange(ref _hexGroupFlushCount, 0);
            Interlocked.Exchange(ref _processedRxByteCount, 0);
            Interlocked.Exchange(ref _hexAcceptedByteCount, 0);
            Interlocked.Exchange(ref _hexEmittedByteCount, 0);
            _lastHexGroupFlushTimeText = "(none)";
            Volatile.Write(ref _partialLineBufferLength, 0);
            Volatile.Write(ref _maxPartialLineBufferLength, 0);
            Volatile.Write(ref _lastRxChunkGapTicks, -1);
            Volatile.Write(ref _lastRxChunkTimestamp, 0);
            Volatile.Write(ref _lastRxChunkHadNewline, 0);
            Volatile.Write(ref _noNewlineRxDetected, 0);
            Volatile.Write(ref _lastPartialFinalizedByNewline, 0);
            Interlocked.Exchange(ref _partialRxFlushCount, 0);
            Interlocked.Exchange(ref _partialDuplicateSuppressionCount, 0);
            _lastPartialRxFlushTimeText = "(none)";
            _logs = CreateLogChannel();
            _externalPending = false;
            _bridgeLogs?.StartOrdering(_logs.Writer);
            _pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _pipelineTask = Task.Run(() => ProcessAsync(source, settings.Clone(), _pipelineCancellation.Token), CancellationToken.None);
            RaiseStatusChanged();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCurrentPipelineAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    // The serial producer must be closed first. Keep consuming its queued bytes
    // and flush the final partial line before completing the output channel.
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_pipelineTask is not null)
            {
                try
                {
                    await _pipelineTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
                catch
                {
                    _pipelineCancellation?.Cancel();
                    throw;
                }
            }

            await StopCurrentPipelineAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task ProcessAsync(ChannelReader<ReceivedByteChunk> source, SerialSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var activeDisplayMode = GetConfiguredRxDisplayMode();
            var observedDisplayConfigurationVersion = GetDisplayConfigurationVersion();
            DateTimeOffset? flushDueAt = null;
            long? lastHexReceiveTimestamp = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var configuredDisplayMode = GetConfiguredRxDisplayMode();
                var currentDisplayConfigurationVersion = GetDisplayConfigurationVersion();
                if (currentDisplayConfigurationVersion != observedDisplayConfigurationVersion)
                {
                    observedDisplayConfigurationVersion = currentDisplayConfigurationVersion;
                    if (configuredDisplayMode == activeDisplayMode &&
                        activeDisplayMode == RxDisplayMode.Hex &&
                        Volatile.Read(ref _hexGroupOpen) != 0)
                    {
                        flushDueAt = null;
                    }
                }

                if (configuredDisplayMode != activeDisplayMode)
                {
                    if (activeDisplayMode == RxDisplayMode.Hex)
                    {
                        await FlushHexGroupAsync(settings, cancellationToken, modeChanged: true);
                    }
                    else
                    {
                        await FinalizeTerminalPartialForModeSwitchAsync(settings, cancellationToken);
                    }

                    activeDisplayMode = configuredDisplayMode;
                    flushDueAt = null;
                    lastHexReceiveTimestamp = null;
                    continue;
                }

                if (activeDisplayMode == RxDisplayMode.Hex)
                {
                    if (Volatile.Read(ref _hexGroupOpen) == 0)
                    {
                        flushDueAt = null;
                        if (!await source.WaitToReadAsync(cancellationToken))
                        {
                            break;
                        }

                        if (GetConfiguredRxDisplayMode() != activeDisplayMode)
                        {
                            continue;
                        }

                        var initialDrain = await DrainAvailableHexChunksAsync(
                            source,
                            settings,
                            lastHexReceiveTimestamp,
                            cancellationToken);
                        lastHexReceiveTimestamp = initialDrain.LastReceivedTimestamp;

                        continue;
                    }

                    var hexDelay = GetHexRemainingDelay(lastHexReceiveTimestamp);
                    if (hexDelay <= TimeSpan.Zero)
                    {
                        var expiredDrain = await DrainAvailableHexChunksAsync(
                            source,
                            settings,
                            lastHexReceiveTimestamp,
                            cancellationToken);
                        lastHexReceiveTimestamp = expiredDrain.LastReceivedTimestamp;
                        if (expiredDrain.DrainedAny || GetHexRemainingDelay(lastHexReceiveTimestamp) > TimeSpan.Zero)
                        {
                            continue;
                        }

                        await FlushHexGroupAsync(settings, cancellationToken);
                        lastHexReceiveTimestamp = null;
                        continue;
                    }

                    try
                    {
                        var configurationSnapshot = GetDisplayConfigurationSnapshot();
                        if (configurationSnapshot.Version != observedDisplayConfigurationVersion)
                        {
                            observedDisplayConfigurationVersion = configurationSnapshot.Version;
                            continue;
                        }

                        using var hexWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            configurationSnapshot.Token);
                        var waitForHexDataTask = source.WaitToReadAsync(hexWaitCancellation.Token).AsTask();
                        // Round up so sub-millisecond remainders yield instead of
                        // repeatedly completing a zero-length delay.
                        var hexFlushTask = Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(hexDelay.TotalMilliseconds)), hexWaitCancellation.Token);
                        var hexCompletedTask = await Task.WhenAny(waitForHexDataTask, hexFlushTask);
                        if (hexCompletedTask == hexFlushTask)
                        {
                            await hexFlushTask;
                            hexWaitCancellation.Cancel();
                            var timedDrain = await DrainAvailableHexChunksAsync(
                                source,
                                settings,
                                lastHexReceiveTimestamp,
                                cancellationToken);
                            lastHexReceiveTimestamp = timedDrain.LastReceivedTimestamp;
                            // A timer wakeup is only a prompt to check the deadline.
                            // Recheck the monotonic clock before closing the group.
                            if (timedDrain.DrainedAny || GetHexRemainingDelay(lastHexReceiveTimestamp) > TimeSpan.Zero)
                            {
                                continue;
                            }

                            await FlushHexGroupAsync(settings, cancellationToken);
                            lastHexReceiveTimestamp = null;
                            continue;
                        }

                        var hasHexData = await waitForHexDataTask;
                        hexWaitCancellation.Cancel();
                        if (!hasHexData)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // A live mode/timeout change wakes the current wait.
                        // Recalculate from the last received byte so shortening
                        // can flush immediately and lengthening keeps the group.
                        observedDisplayConfigurationVersion = GetDisplayConfigurationVersion();
                        continue;
                    }

                    if (GetConfiguredRxDisplayMode() != activeDisplayMode)
                    {
                        continue;
                    }

                    var dataDrain = await DrainAvailableHexChunksAsync(
                        source,
                        settings,
                        lastHexReceiveTimestamp,
                        cancellationToken);
                    lastHexReceiveTimestamp = dataDrain.LastReceivedTimestamp;
                    continue;
                }

                if (_lineParser.PartialBufferLength <= 0)
                {
                    flushDueAt = null;
                    try
                    {
                        var configurationSnapshot = GetDisplayConfigurationSnapshot();
                        if (configurationSnapshot.Version != observedDisplayConfigurationVersion)
                        {
                            observedDisplayConfigurationVersion = configurationSnapshot.Version;
                            continue;
                        }

                        using var terminalWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            configurationSnapshot.Token);
                        if (!await source.WaitToReadAsync(terminalWaitCancellation.Token))
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        observedDisplayConfigurationVersion = GetDisplayConfigurationVersion();
                        continue;
                    }

                    if (GetConfiguredRxDisplayMode() != activeDisplayMode)
                    {
                        continue;
                    }

                    await DrainAvailableRxChunksAsync(source, settings, cancellationToken);
                    if (_lineParser.PartialBufferLength > 0)
                    {
                        flushDueAt = DateTimeOffset.UtcNow + PartialFlushInterval;
                    }

                    continue;
                }

                flushDueAt ??= DateTimeOffset.UtcNow + PartialFlushInterval;
                var delay = flushDueAt.Value - DateTimeOffset.UtcNow;
                if (delay <= TimeSpan.Zero)
                {
                    await FlushPartialRxAsync(settings, cancellationToken);
                    flushDueAt = _lineParser.PartialBufferLength > 0
                        ? DateTimeOffset.UtcNow + PartialFlushInterval
                        : null;
                    continue;
                }

                try
                {
                    var configurationSnapshot = GetDisplayConfigurationSnapshot();
                    if (configurationSnapshot.Version != observedDisplayConfigurationVersion)
                    {
                        observedDisplayConfigurationVersion = configurationSnapshot.Version;
                        continue;
                    }

                    using var terminalWaitCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        configurationSnapshot.Token);
                    var waitForDataTask = source.WaitToReadAsync(terminalWaitCancellation.Token).AsTask();
                    var partialFlushTask = Task.Delay(delay, terminalWaitCancellation.Token);
                    var completedTask = await Task.WhenAny(waitForDataTask, partialFlushTask);
                    if (completedTask == partialFlushTask)
                    {
                        await partialFlushTask;
                        terminalWaitCancellation.Cancel();
                        await FlushPartialRxAsync(settings, cancellationToken);
                        flushDueAt = _lineParser.PartialBufferLength > 0
                            ? DateTimeOffset.UtcNow + PartialFlushInterval
                            : null;
                        continue;
                    }

                    var hasTerminalData = await waitForDataTask;
                    terminalWaitCancellation.Cancel();
                    if (!hasTerminalData)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    observedDisplayConfigurationVersion = GetDisplayConfigurationVersion();
                    continue;
                }

                if (GetConfiguredRxDisplayMode() != activeDisplayMode)
                {
                    continue;
                }

                await DrainAvailableRxChunksAsync(source, settings, cancellationToken);
                if (_lineParser.PartialBufferLength <= 0)
                {
                    flushDueAt = null;
                }
            }

            if (_bridgeLogs is not null)
            {
                await _bridgeLogs.FlushAsync(interleaved: false, cancellationToken);
                _externalPending = false;
            }
            if (activeDisplayMode == RxDisplayMode.Hex)
            {
                await FlushHexGroupAsync(settings, cancellationToken);
            }
            else
            {
                await FlushPartialRxAsync(settings, cancellationToken, endOfStream: true);
                await FlushTerminalDecoderTailAsync(settings, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportError($"Log pipeline failed: {ex.Message}");
        }
        finally
        {
            _directionFlush?.Dispose();
            _directionFlush = null;
            _bridgeLogs?.StopOrdering();
            // Cancellation must not carry an old session's decoder bytes into
            // the next session. Do not block shutdown behind a full log queue.
            TryFlushTerminalAtStop(settings);
            Volatile.Write(ref _partialLineBufferLength, _lineParser.PartialBufferLength);
            UpdateMax(ref _maxPartialLineBufferLength, _lineParser.PartialBufferLength);
            _logs.Writer.TryComplete();
            RaiseStatusChanged();
        }
    }

    private RxDisplayMode GetConfiguredRxDisplayMode()
    {
        return Volatile.Read(ref _configuredRxDisplayMode) == (int)RxDisplayMode.Hex
            ? RxDisplayMode.Hex
            : RxDisplayMode.Terminal;
    }

    private TimeSpan GetHexGroupTimeout()
    {
        return TimeSpan.FromMilliseconds(Math.Clamp(HexGroupTimeoutMs, 1, 5_000));
    }

    private TimeSpan GetHexRemainingDelay(long? lastReceivedTimestamp)
    {
        if (!lastReceivedTimestamp.HasValue)
        {
            return GetHexGroupTimeout();
        }

        // A full interval read can be followed by a partial read that
        // completes only after the driver itself has waited for idle.
        // Arrival of the next chunk or channel completion wakes us sooner.
        if (_nativeProgress?.ContinuesGroup(lastReceivedTimestamp.Value, GetHexGroupTimeout()) == true)
            return TimeSpan.FromMilliseconds(100);

        return IdleGapBoundaryDetector.GetRemainingDelay(
            lastReceivedTimestamp,
            Stopwatch.GetTimestamp(),
            GetHexGroupTimeout());
    }

    private (CancellationToken Token, long Version) GetDisplayConfigurationSnapshot()
    {
        lock (_displayConfigurationGate)
        {
            return (_displayConfigurationChanged.Token, _displayConfigurationVersion);
        }
    }

    private long GetDisplayConfigurationVersion()
    {
        lock (_displayConfigurationGate)
        {
            return _displayConfigurationVersion;
        }
    }

    private async Task<(bool DrainedAny, long? LastReceivedTimestamp)> DrainAvailableHexChunksAsync(
        ChannelReader<ReceivedByteChunk> source,
        SerialSettings settings,
        long? lastReceivedTimestamp,
        CancellationToken cancellationToken)
    {
        var drainedAny = false;
        while (GetConfiguredRxDisplayMode() == RxDisplayMode.Hex && source.TryRead(out var chunk))
        {
            using var lease = chunk;
            if (chunk.External is { } external)
            {
                await FlushHexSegmentAsync(settings, cancellationToken);
                _hexGroupReceivedAt = null;
                await _bridgeLogs!.AdmitAsync(external, cancellationToken);
                _externalPending = true;
                continue;
            }
            if (_externalPending) await FinishExternalAsync(cancellationToken);
            var receipt = RuleSource?.Capture();
            if (_receipt is not null && !_receipt.Continues(receipt))
            {
                await FlushHexGroupAsync(settings, cancellationToken);
                lastReceivedTimestamp = null;
            }
            _receipt = receipt;
            if (await EndDiscontinuousInputAsync(chunk, settings, RxDisplayMode.Hex, cancellationToken))
                lastReceivedTimestamp = null;
            var bytes = chunk.Memory;
            if (bytes.Length == 0)
            {
                continue;
            }

            drainedAny = true;
            // Preserve receive order even if multiple mock producers race to
            // enqueue. Real serial RX has a single producer.
            _nativeProgress = chunk.Progress;
            var observation = IdleGapBoundaryDetector.Observe(
                lastReceivedTimestamp,
                chunk.GroupTimestamp,
                GetHexGroupTimeout());
            var receivedTimestamp = Math.Max(chunk.ReceivedTimestamp, observation.NormalizedTimestamp);
            if (Volatile.Read(ref _hexGroupOpen) != 0 &&
                observation.StartsNewGroup)
            {
                await FlushHexGroupAsync(settings, cancellationToken);
            }

            // Preserve the original bytes and existing boundary decision.
            // Mark this group when the driver could not time all of its input.
            _hexGroupRisk |= chunk.BoundaryRisk;
            _hexGroupReceivedAt ??= chunk.ReceivedAt;
            Interlocked.Add(ref _processedRxByteCount, bytes.Length);
            Interlocked.Add(ref _hexAcceptedByteCount, bytes.Length);
            Interlocked.Add(ref _hexCurrentGroupByteCount, bytes.Length);
            Volatile.Write(ref _hexGroupOpen, 1);
            RecordRxChunk(
                bytes.Span,
                parsedLineCount: 0,
                ContainsLineEnding(bytes.Span, settings.RxLineEnding),
                receivedTimestamp);

            // This is only a bounded-memory transport segment. No newline is
            // emitted here, so segments still appear as one HEX packet line.
            var remaining = bytes;
            while (!remaining.IsEmpty)
            {
                var length = Math.Min(remaining.Length, ReceivedByteChunk.MaxParserChunkBytes);
                _hexPendingBytes.AddRange(remaining.Span[..length]);
                _hexPendingReads.Add(new HexRead(_hexPendingBytes.Count, chunk.ReceivedAt));
                remaining = remaining[length..];
                Volatile.Write(ref _hexPendingByteCount, _hexPendingBytes.Count);
                if (_hexPendingBytes.Count >= HexStreamingSegmentBytes)
                    await FlushHexSegmentAsync(settings, cancellationToken);
            }

            if (chunk.EndsAtNativeIdleBoundary)
            {
                // Win32 already waited for this profile's inter-byte timeout
                // before completing the read. Do not wait a second time.
                await FlushHexGroupAsync(settings, cancellationToken);
                lastReceivedTimestamp = null;
            }
            else
            {
                // Mock/immediate transports and conservative full-buffer
                // batches still use the application-level timeout fallback.
                lastReceivedTimestamp = receivedTimestamp;
            }
        }

        return (drainedAny, lastReceivedTimestamp);
    }

    private async Task FlushHexSegmentAsync(SerialSettings settings, CancellationToken cancellationToken)
    {
        if (_hexPendingBytes.Count == 0)
        {
            return;
        }

        var bytes = _hexPendingBytes.ToArray();
        _hexPendingBytes.Clear();
        // The log keeps the group's start time. Events use the read that
        // supplied the last byte of each match, even in a later segment.
        var reads = _hexPendingReads.Count == 1 && _hexPendingReads[0].ReceivedAt == _hexGroupReceivedAt
            ? null : _hexPendingReads.ToArray();
        _hexPendingReads.Clear();
        Volatile.Write(ref _hexPendingByteCount, 0);
        var sequenceNumber = Interlocked.Increment(ref _sequenceNumber);
        var text = DecodeHexTextSafely(bytes, settings.Encoding);
        await _logs.Writer.WriteAsync(
            LogLine.HexSegment(text, bytes, sequenceNumber, _hexGroupReceivedAt, reads, _hexGroupRisk).OnStream(_streamId, _receipt),
            cancellationToken);
        Interlocked.Add(ref _hexEmittedByteCount, bytes.Length);
        AddParsedLine();
    }

    private async Task FlushHexGroupAsync(SerialSettings settings, CancellationToken cancellationToken,
        bool modeChanged = false)
    {
        if (Volatile.Read(ref _hexGroupOpen) == 0)
        {
            return;
        }

        await FlushHexSegmentAsync(settings, cancellationToken);
        var sequenceNumber = Interlocked.Increment(ref _sequenceNumber);
        // Ordinary idle ends matching for this packet but preserves event
        // intervals. Input loss gets its own boundary in EndDiscontinuousInputAsync.
        var end = modeChanged ? LogLine.RxStreamBoundary(sequenceNumber) : LogLine.RxPartialTerminator(sequenceNumber);
        await _logs.Writer.WriteAsync(end.OnStream(_streamId, _receipt), cancellationToken);
        Volatile.Write(ref _lastHexGroupByteCount, Volatile.Read(ref _hexCurrentGroupByteCount));
        Volatile.Write(ref _hexCurrentGroupByteCount, 0);
        Volatile.Write(ref _hexGroupOpen, 0);
        _hexGroupRisk = HexBoundaryRisk.None;
        _hexGroupReceivedAt = null;
        Interlocked.Increment(ref _hexGroupFlushCount);
        Interlocked.Exchange(
            ref _lastHexGroupFlushTimeText,
            DateTimeOffset.Now.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        RaiseStatusChanged();
    }

    private async Task FinalizeTerminalPartialForModeSwitchAsync(
        SerialSettings settings,
        CancellationToken cancellationToken)
    {
        var hadPendingPartialTerminator = _lineParser.HasPendingPartialTerminator;
        var flushedPartial = await FlushPartialRxAsync(settings, cancellationToken, endOfStream: true);
        var flushedDecoderTail = await FlushTerminalDecoderTailAsync(settings, cancellationToken);
        _lineParser.Clear();
        if (!flushedPartial && !hadPendingPartialTerminator && !flushedDecoderTail)
        {
            RecordPartialBufferLength();
            return;
        }

        var sequenceNumber = Interlocked.Increment(ref _sequenceNumber);
        await _logs.Writer.WriteAsync(LogLine.RxStreamBoundary(sequenceNumber, _terminalReceivedAt), cancellationToken);
        RecordPartialBufferLength();
    }

    private async Task DrainAvailableRxChunksAsync(
        ChannelReader<ReceivedByteChunk> source,
        SerialSettings settings,
        CancellationToken cancellationToken)
    {
        while (GetConfiguredRxDisplayMode() == RxDisplayMode.Terminal && source.TryRead(out var chunk))
        {
            using var lease = chunk;
            if (chunk.External is { } external)
            {
                await FlushPartialRxAsync(settings, cancellationToken);
                await _bridgeLogs!.AdmitAsync(external, cancellationToken);
                _externalPending = true;
                continue;
            }
            if (_externalPending) await FinishExternalAsync(cancellationToken);
            var receipt = RuleSource?.Capture();
            if (_receipt is not null && !_receipt.Continues(receipt))
                await FlushPartialRxAsync(settings, cancellationToken);
            _receipt = receipt;
            await EndDiscontinuousInputAsync(chunk, settings, RxDisplayMode.Terminal, cancellationToken);
            await ProcessRxChunkAsync(chunk, settings, cancellationToken);
            if (_lineParser.PartialBufferLength >= PartialFlushThresholdBytes)
            {
                await FlushPartialRxAsync(settings, cancellationToken);
            }
        }
    }

    private async Task<bool> EndDiscontinuousInputAsync(ReceivedByteChunk chunk, SerialSettings settings,
        RxDisplayMode mode, CancellationToken cancellationToken)
    {
        if (chunk.StreamOffset is not { } offset) return false;
        var expected = _nextRxStreamOffset;
        _nextRxStreamOffset = offset + chunk.Length;
        if (offset == expected && !chunk.FollowsOverrun) return false;

        // Preserve accepted bytes on each side, but never decode or match across
        // missing input. A transport gap is independent of display segmentation.
        if (mode == RxDisplayMode.Hex) await FlushHexGroupAsync(settings, cancellationToken);
        else await FinalizeTerminalPartialForModeSwitchAsync(settings, cancellationToken);
        _lineParser.Clear();
        _terminalDecoder = null;
        await _logs.Writer.WriteAsync(LogLine.RxStreamBoundary(Interlocked.Increment(ref _sequenceNumber), chunk.ReceivedAt), cancellationToken);
        var message = chunk.FollowsOverrun
            ? "RX data gap: the serial driver reported an overrun. The number of lost bytes is unknown."
            : offset > expected
                ? $"RX data gap: {offset - expected:N0} byte(s) omitted before parser input."
                : "RX data gap: parser input moved backwards in the transport stream.";
        await _logs.Writer.WriteAsync(LogLine.System(message), cancellationToken);
        ReportError(message);
        return true;
    }

    private async Task ProcessRxChunkAsync(
        ReceivedByteChunk chunk,
        SerialSettings settings,
        CancellationToken cancellationToken)
    {
        var bytes = chunk.Memory;
        if (bytes.Length > 0) _terminalReceivedAt = chunk.ReceivedAt;
        Interlocked.Add(ref _processedRxByteCount, bytes.Length);
        var parsedLinesInChunk = 0;
        var remaining = bytes;
        while (!remaining.IsEmpty)
        {
            var length = Math.Min(remaining.Length, ReceivedByteChunk.MaxParserChunkBytes);
            foreach (var rawLine in _lineParser.Append(remaining[..length], settings.RxLineEnding))
            {
                await WriteRawLineAsync(rawLine, settings, cancellationToken);
                parsedLinesInChunk++;
            }
            remaining = remaining[length..];
            if (!remaining.IsEmpty && _lineParser.PartialBufferLength >= PartialFlushThresholdBytes)
                await FlushPartialRxAsync(settings, cancellationToken);
        }

        var hadNewline = ContainsLineEnding(bytes.Span, settings.RxLineEnding);
        RecordRxChunk(bytes.Span, parsedLinesInChunk, hadNewline, chunk.ReceivedTimestamp);
        RecordPartialBufferLength();
    }

    private async Task<bool> FlushPartialRxAsync(SerialSettings settings, CancellationToken cancellationToken, bool endOfStream = false)
    {
        var rawLine = _lineParser.FlushPartial(settings.RxLineEnding, endOfStream);
        if (rawLine is null)
        {
            RecordPartialBufferLength();
            return false;
        }

        await WriteRawLineAsync(rawLine, settings, cancellationToken);
        Interlocked.Increment(ref _partialRxFlushCount);
        Interlocked.Exchange(
            ref _lastPartialRxFlushTimeText,
            DateTimeOffset.Now.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        RecordPartialBufferLength();
        RaiseStatusChanged();
        return true;
    }

    private async Task WriteRawLineAsync(
        RawLogLine rawLine,
        SerialSettings settings,
        CancellationToken cancellationToken)
    {
        if (rawLine.IsPartialTerminator)
        {
            await FlushTerminalDecoderTailAsync(settings, cancellationToken);
            var terminatorSequence = Interlocked.Increment(ref _sequenceNumber);
            await _logs.Writer.WriteAsync(LogLine.RxPartialTerminator(terminatorSequence, _terminalReceivedAt).OnStream(_streamId, _receipt), cancellationToken);
            Volatile.Write(ref _lastPartialFinalizedByNewline, 1);
            Interlocked.Increment(ref _partialDuplicateSuppressionCount);
            RaiseStatusChanged();
            return;
        }

        var sequenceNumber = Interlocked.Increment(ref _sequenceNumber);
        var decoded = DecodeTerminalSafely(rawLine.Bytes, settings.Encoding, flush: !rawLine.IsPartial);
        var line = LogLine.Rx(decoded.Text, rawLine.Bytes, sequenceNumber, rawLine.IsPartial, timestamp: _terminalReceivedAt);

        await WriteTerminalSegmentAsync(line, cancellationToken);
        if (rawLine.IsPartial)
        {
            Volatile.Write(ref _lastPartialFinalizedByNewline, 0);
        }
    }

    private DecodeResult DecodeTerminalSafely(byte[] bytes, RxEncodingMode encodingMode, bool flush)
    {
        try
        {
            if (encodingMode == RxEncodingMode.Hex) return _decoder.Decode(bytes, encodingMode);
            _terminalDecoder ??= new StreamingEncodingDecoder(encodingMode);
            var decoded = _terminalDecoder.Decode(bytes, flush);
            // A successful flush consumes the decoder tail. The same worker
            // can reuse the decoder until an error, input gap or new session.
            if (decoded.HadError)
            {
                Interlocked.Increment(ref _decodeErrorCount);
                RaiseStatusChanged();
            }
            return decoded;
        }
        catch (Exception ex)
        {
            _terminalDecoder = null;
            Interlocked.Increment(ref _decodeErrorCount);
            ReportError($"Line decode failed: {ex.Message}");
            RaiseStatusChanged();
            return new DecodeResult("<decode error>", HadError: true);
        }
    }

    private async Task<bool> FlushTerminalDecoderTailAsync(SerialSettings settings, CancellationToken token)
    {
        if (_terminalDecoder is null) return false;
        token.ThrowIfCancellationRequested();
        var decoded = DecodeTerminalSafely(Array.Empty<byte>(), settings.Encoding, flush: true);
        if (decoded.Text.Length == 0) return false;
        var sequence = Interlocked.Increment(ref _sequenceNumber);
        // Raw bytes were already emitted with the earlier partial segment.
        var line = LogLine.Rx(decoded.Text, Array.Empty<byte>(), sequence, isPartialRxSegment: true, timestamp: _terminalReceivedAt);
        await WriteTerminalSegmentAsync(line, token);
        return true;
    }

    private async Task WriteTerminalSegmentAsync(LogLine line, CancellationToken token)
    {
        line.OnStream(_streamId, _receipt);
        try { await _logs.Writer.WriteAsync(line, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The parser/decoder has already consumed these bytes. Keep the
            // record if Stop raced with the write, but never wait
            // for capacity on an aborted pipeline's bounded output channel.
            if (_logs.Writer.TryWrite(line)) AddParsedLine();
            throw;
        }
        AddParsedLine();
    }

    private void TryFlushTerminalAtStop(SerialSettings settings)
    {
        try
        {
            if (_lineParser.FlushPartial(settings.RxLineEnding, endOfStream: true) is { } raw)
            {
                var decoded = DecodeTerminalSafely(raw.Bytes, settings.Encoding, flush: false);
                var sequence = Interlocked.Increment(ref _sequenceNumber);
                if (_logs.Writer.TryWrite(LogLine.Rx(decoded.Text, raw.Bytes, sequence, isPartialRxSegment: true, timestamp: _terminalReceivedAt).OnStream(_streamId, _receipt)))
                    AddParsedLine();
            }
            if (_terminalDecoder is not null)
            {
                var decoded = DecodeTerminalSafely(Array.Empty<byte>(), settings.Encoding, flush: true);
                if (decoded.Text.Length > 0)
                {
                    var sequence = Interlocked.Increment(ref _sequenceNumber);
                    if (_logs.Writer.TryWrite(LogLine.Rx(decoded.Text, Array.Empty<byte>(), sequence, isPartialRxSegment: true, timestamp: _terminalReceivedAt).OnStream(_streamId, _receipt)))
                        AddParsedLine();
                }
            }
        }
        catch (Exception ex) { ReportError($"Final line decode failed: {ex.Message}"); }
        finally { _terminalDecoder = null; _lineParser.Clear(); }
    }

    private string DecodeHexTextSafely(byte[] bytes, RxEncodingMode encodingMode)
    {
        try
        {
            // HEX accepts arbitrary binary data. Keep the compatibility text
            // with the same '?' fallback, without throwing on non-text bytes.
            _hexTextEncoding ??= EncodingDecoder.CreateEncoding(encodingMode, DecoderFallback.ReplacementFallback);
            return _hexTextEncoding.GetString(bytes);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _decodeErrorCount);
            ReportError($"Line decode failed: {ex.Message}");
            RaiseStatusChanged();
            return "<decode error>";
        }
    }

    private async Task StopCurrentPipelineAsync(CancellationToken cancellationToken)
    {
        _pipelineCancellation?.Cancel();

        if (_pipelineTask is not null)
        {
            try
            {
                await _pipelineTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        // If the caller stops waiting, retain the task so the next StartAsync
        // joins it before replacing the channel that its finally block closes.
        _pipelineCancellation?.Dispose();
        _pipelineCancellation = null;
        _pipelineTask = null;
    }

    private void AddParsedLine()
    {
        var parsedLines = Interlocked.Increment(ref _parsedLineCount);
        if (parsedLines == 1 || parsedLines % 16 == 0)
        {
            RaiseStatusChanged();
        }
    }

    private void RecordRxChunk(ReadOnlySpan<byte> bytes, int parsedLineCount, bool hadNewline, long receivedTimestamp)
    {
        var byteCount = bytes.Length;
        var previousTimestamp = Interlocked.Exchange(ref _lastRxChunkTimestamp, receivedTimestamp);
        var gapTicks = previousTimestamp > 0 && receivedTimestamp >= previousTimestamp
            ? Stopwatch.GetElapsedTime(previousTimestamp, receivedTimestamp).Ticks
            : -1;
        Volatile.Write(ref _lastRxChunkBytes, Math.Max(0, byteCount));
        Volatile.Write(ref _lastRxChunkGapTicks, gapTicks);
        Interlocked.Exchange(ref _lastRxRawBytesHexPreview, BuildHexPreview(bytes));
        Volatile.Write(ref _lastRxContainedTabByte, ContainsByte(bytes, 0x09) ? 1 : 0);
        Volatile.Write(ref _lastRxContainedLiteralBackslashT, ContainsSequence(bytes, 0x5C, 0x74) ? 1 : 0);
        Volatile.Write(ref _lastRxChunkParsedLines, Math.Max(0, parsedLineCount));
        Volatile.Write(ref _lastRxChunkHadNewline, hadNewline ? 1 : 0);
        if (!hadNewline && byteCount > 0)
        {
            Volatile.Write(ref _noNewlineRxDetected, 1);
        }

        UpdateMax(ref _maxRxChunkParsedLines, parsedLineCount);
    }

    private void RecordPartialBufferLength()
    {
        var length = _lineParser.PartialBufferLength;
        Volatile.Write(ref _partialLineBufferLength, length);
        UpdateMax(ref _maxPartialLineBufferLength, length);
    }

    private static string BuildHexPreview(ReadOnlySpan<byte> bytes) => HexFormatter.Preview(bytes, RawBytePreviewLimit);

    private static bool ContainsByte(ReadOnlySpan<byte> bytes, byte value) => bytes.Contains(value);

    private static bool ContainsSequence(ReadOnlySpan<byte> bytes, byte first, byte second) =>
        bytes.IndexOf([first, second]) >= 0;

    private static bool ContainsLineEnding(ReadOnlySpan<byte> bytes, RxLineEndingMode mode)
    {
        return mode switch
        {
            RxLineEndingMode.Cr => ContainsByte(bytes, (byte)'\r'),
            RxLineEndingMode.Lf => ContainsByte(bytes, (byte)'\n'),
            RxLineEndingMode.Crlf => ContainsSequence(bytes, (byte)'\r', (byte)'\n'),
            _ => ContainsByte(bytes, (byte)'\r') || ContainsByte(bytes, (byte)'\n')
        };
    }

    private static void UpdateMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }

    private void ReportError(string message) => SerialObservers.Raise(this, Error, message, nameof(Error));

    private void RaiseStatusChanged() => SerialObservers.Status(this, StatusChanged);

    private static Channel<LogLine> CreateLogChannel() =>
        new ByteBoundedChannel<LogLine>(10_000, 32L * 1024 * 1024, LogViewMemoryPolicy.EstimateRetainedBytes);
}

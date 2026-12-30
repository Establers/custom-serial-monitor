using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class EventDetector : IEventDetector
{
    private const int InputQueueCapacity = 100_000;
    private const int OutputQueueCapacity = 20_000;
    private const int SequenceTriggerQueueCapacity = 1;
    private const int MaxPendingContextCaptures = 1_000;
    private const int ContextCaptureOverloadHighWatermarkValue = 200;
    private const int ContextCaptureOverloadLowWatermarkValue = 100;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly StreamingEventRuleMatcher _streamingMatcher = new();
    private readonly StreamingEventRuleMatcher _externalMatcher = new();

    private StreamingEventRuleMatcher MatcherFor(LogLine line) =>
        line.IsExternalInput ? _externalMatcher : _streamingMatcher;
    // Reused by the single detector worker. One sample per matching read,
    // independent of how often a pattern repeats inside that read.
    private readonly List<(DateTimeOffset Timestamp, int Count)> _hexSamples = new();
    internal RulePlan CurrentPlan => Volatile.Read(ref _plan);
    internal readonly record struct DetectorInput(LogLine Line, long StatisticsGeneration, RulePlan Plan);
    private Channel<DetectorInput> _input = CreateInputQueue();
    private Channel<DetectedEvent> _events = CreateEventQueue();
    private Channel<DetectedEvent> _sequenceTriggerEvents = CreateSequenceTriggerQueue();
    private Channel<DetectedEventContext> _completedContexts = CreateEventContextQueue();
    private CancellationTokenSource? _cancellation;
    private Task? _detectorTask;
    private RulePlan _plan = new([], LogRuleMatchMode.Terminal, new());
    private EventContextSettings _contextSettings = new();
    private readonly Queue<IArchivedLogLine> _beforeContextBuffer = new();
    private ContextLineArchive? _contextArchive;
    private string? _contextArchiveFailure;
    private ChannelMemoryBudget<LogLine> _inputMemory = NewInputMemory();
    private ChannelMemoryBudget<DetectedEvent> _eventMemory = NewEventMemory();
    private ChannelMemoryBudget<DetectedEventContext> _contextMemory = NewContextMemory();
    private readonly object _inputAdmissionGate = new();
    private bool _inputGapPending;
    private readonly List<EventContextCapture> _pendingContextCaptures = new();
    private readonly record struct LastHit(DateTimeOffset At, string RuleName, string Direction, string Message);
    private LastHit? _lastHit;
    private string? _lastError;
    private string? _lastRuleEvaluationError;
    private string? _lastHexRuleMatchName;
    private string? _lastHexRuleMatchBytesPreview;
    private readonly byte[] _previewBytes = new byte[16];
    private int _previewLength = -1;
    private long _detectedEventCount;
    private long _errorCount;
    private long _droppedInputLineCount;
    private int _pendingInputLineCount;
    private long _droppedOutputEventCount;
    private long _coalescedSequenceTriggerCount;
    private long _contextCapturesStartedCount;
    private long _contextCapturesCompletedCount;
    private long _contextCaptureDroppedCount;
    private long _contextCaptureFailedCount;
    private long _contextCaptureScanLineCount;
    private long _contextCaptureEntriesVisited;
    private int _maxContextCaptureScanCount;
    private long _contextCaptureOverloadSkippedCount;
    private long _contextCaptureOverloadTransitionCount;
    private long _lastContextCaptureOverloadTransitionUtcTicks;
    private long _ruleEvaluationErrorCount;
    private int _compiledTerminalRuleCount;
    private int _compiledHexRuleCount;
    private int _invalidCompiledRuleCount;
    private int _activePendingContextCount;
    private int _isContextCaptureOverloadActive;
    private bool _isRunning;
    private volatile bool _disposed;

    public event EventHandler<string>? Error;

    public event EventHandler? StatusChanged;

    public ChannelReader<DetectedEvent> DetectedEvents => _eventMemory.Wrap(_events.Reader);

    public ChannelReader<DetectedEvent> SequenceTriggerEvents => _sequenceTriggerEvents.Reader;

    public ChannelReader<DetectedEventContext> CompletedEventContexts => _contextMemory.Wrap(_completedContexts.Reader);

    private static ChannelMemoryBudget<LogLine> NewInputMemory() => new(EventViewMemoryPolicy.DetectorInputBytes, LogViewMemoryPolicy.EstimateRetainedBytes);
    private static ChannelMemoryBudget<DetectedEvent> NewEventMemory() => new(EventViewMemoryPolicy.DetectorOutputBytes, EventViewMemoryPolicy.Estimate);
    private static ChannelMemoryBudget<DetectedEventContext> NewContextMemory() => new(EventViewMemoryPolicy.DetectorOutputBytes, EventViewMemoryPolicy.Estimate);

    public bool IsRunning
    {
        get
        {
            lock (_stateGate)
            {
                return _isRunning;
            }
        }
    }

    public int EventRuleCount => Volatile.Read(ref _plan).Rules.Length;

    public int CompiledTerminalRuleCount => Volatile.Read(ref _compiledTerminalRuleCount);

    public int CompiledHexRuleCount => Volatile.Read(ref _compiledHexRuleCount);

    public LogRuleMatchMode ActiveRuleMode => Volatile.Read(ref _plan).Mode;

    internal bool IsCurrent(DetectedEvent item) =>
        item.ActionScope is null || ReferenceEquals(item.ActionScope, Volatile.Read(ref _plan).Scope);

    internal void ChangeSession()
    {
        lock (_inputAdmissionGate)
            Volatile.Write(ref _plan, _plan with { Scope = new object() });
    }

    public int InvalidCompiledRuleCount => Volatile.Read(ref _invalidCompiledRuleCount);

    public EventStatistics Statistics { get; } = new();

    // Detailed consumers can still request line evidence. The statistics tab
    // needs only the counters and independent notification / trigger channels.
    public bool CaptureEventDetails { get; init; } = true;

    public long DetectedEventCount => Interlocked.Read(ref _detectedEventCount);

    public long ErrorCount => Interlocked.Read(ref _errorCount);

    public long DroppedInputLineCount => Interlocked.Read(ref _droppedInputLineCount);

    public int PendingInputLineCount => Volatile.Read(ref _pendingInputLineCount);

    public long DroppedOutputEventCount => Interlocked.Read(ref _droppedOutputEventCount);

    public long CoalescedSequenceTriggerCount => Interlocked.Read(ref _coalescedSequenceTriggerCount);

    public long ContextCapturesStartedCount => Interlocked.Read(ref _contextCapturesStartedCount);

    public long ContextCapturesCompletedCount => Interlocked.Read(ref _contextCapturesCompletedCount);

    public int ActivePendingContextCount => Volatile.Read(ref _activePendingContextCount);

    public long ContextCaptureDroppedCount => Interlocked.Read(ref _contextCaptureDroppedCount);

    public long ContextCaptureFailedCount => Interlocked.Read(ref _contextCaptureFailedCount);

    public long ContextCaptureScanLineCount => Interlocked.Read(ref _contextCaptureScanLineCount);

    public long ContextCaptureEntriesVisited => Interlocked.Read(ref _contextCaptureEntriesVisited);

    public int MaxContextCaptureScanCount => Volatile.Read(ref _maxContextCaptureScanCount);

    public bool IsContextCaptureOverloadActive => Volatile.Read(ref _isContextCaptureOverloadActive) != 0;

    public int ContextCaptureOverloadHighWatermark => ContextCaptureOverloadHighWatermarkValue;

    public int ContextCaptureOverloadLowWatermark => ContextCaptureOverloadLowWatermarkValue;

    public long ContextCaptureOverloadSkippedCount => Interlocked.Read(ref _contextCaptureOverloadSkippedCount);

    public long ContextCaptureOverloadTransitionCount => Interlocked.Read(ref _contextCaptureOverloadTransitionCount);

    public DateTimeOffset? LastContextCaptureOverloadTransitionTime
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastContextCaptureOverloadTransitionUtcTicks);
            return ticks <= 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public long RuleEvaluationErrorCount => Interlocked.Read(ref _ruleEvaluationErrorCount);

    public string? LastRuleEvaluationError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastRuleEvaluationError;
            }
        }
    }

    public string? LastHexRuleMatchName
    {
        get
        {
            lock (_stateGate)
            {
                return _lastHexRuleMatchName;
            }
        }
    }

    public string? LastHexRuleMatchBytesPreview
    {
        get
        {
            lock (_stateGate)
            {
                if (_previewLength < 0) return null;
                return _lastHexRuleMatchBytesPreview ??= _previewLength == 0 ? "(none)" :
                    HexFormatter.Format(_previewBytes.AsSpan(0, Math.Min(_previewLength, _previewBytes.Length))) +
                    (_previewLength > _previewBytes.Length ? " ..." : "");
            }
        }
    }

    public string? LastDetectedEventText
    {
        get
        {
            LastHit? latest;
            lock (_stateGate) latest = _lastHit;
            if (latest is not { } hit) return null;
            var direction = hit.Direction;
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[{hit.At.LocalDateTime:yyyy-MM-dd HH:mm:ss.fff}] {hit.RuleName} {direction} {hit.Message}");
        }
    }

    public string? LastError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastError;
            }
        }
    }

    public async Task StartAsync(
        IReadOnlyList<EventRule> rules,
        EventContextSettings contextSettings,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(contextSettings);

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            await StopCurrentAsync(CancellationToken.None);

            Statistics.BreakIntervals();
            ChangeSession();
            UpdateRules(rules);
            Volatile.Write(ref _contextSettings, NormalizeContextSettings(contextSettings));
            _beforeContextBuffer.Clear();
            _streamingMatcher.Reset();
            _externalMatcher.Reset();
            _pendingContextCaptures.Clear();
            if (_contextArchive is not null) await _contextArchive.DisposeAsync();
            _contextArchive = CaptureEventDetails ? new ContextLineArchive() : null;
            _contextArchiveFailure = null;
            _inputMemory = NewInputMemory();
            _inputGapPending = false;
            _eventMemory = NewEventMemory();
            _contextMemory = NewContextMemory();
            Volatile.Write(ref _isContextCaptureOverloadActive, 0);
            SetActivePendingContextCount();
            _input = CreateInputQueue();
            Volatile.Write(ref _pendingInputLineCount, 0);
            _events = CreateEventQueue();
            _sequenceTriggerEvents = CreateSequenceTriggerQueue();
            _completedContexts = CreateEventContextQueue();
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            SetRunning(true, clearLastError: true);
            _detectorTask = Task.Run(() => ProcessEventsAsync(_cancellation.Token), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportError($"Event detector start failed: {ex.Message}");
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public bool TryEnqueue(LogLine line)
    {
        if (!IsRunning || _detectorTask is not { IsCompleted: false })
        {
            return false;
        }

        lock (_inputAdmissionGate)
        {
            // A rejected reconnect/terminator must not let the next accepted
            // record inherit matching state, including sources without IDs.
            if ((!_inputGapPending || TryWriteInput(LogLine.RxStreamBoundary())) && TryWriteInput(line))
            {
                _inputGapPending = false;
                return true;
            }
            _inputGapPending = true;
        }
        Interlocked.Increment(ref _droppedInputLineCount);
        RaiseStatusChanged();
        return false;
    }

    private bool TryWriteInput(LogLine line)
    {
        var reserved = _inputMemory.TryReserve(line);
        if (!reserved) return false;
        Interlocked.Increment(ref _pendingInputLineCount);
        if (_input.Writer.TryWrite(new DetectorInput(line, Statistics.ResetGeneration, line.Receipt?.Events ?? _plan))) return true;
        Interlocked.Decrement(ref _pendingInputLineCount);
        _inputMemory.Release(line);
        return false;
    }

    public void UpdateRules(IReadOnlyList<EventRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var snapshot = rules
            .Where(rule => rule is not null)
            .Select(LogRuleMatcher.Compile)
            .ToArray();
        lock (_inputAdmissionGate)
        {
            var scope = RuleContinuity.SameEvents(_plan.Rules, snapshot) ? _plan.Scope : new object();
            Volatile.Write(ref _plan, new RulePlan(snapshot, _plan.Mode, scope));
        }
        Volatile.Write(ref _compiledTerminalRuleCount, snapshot.Count(rule => rule.IsTerminalRule));
        Volatile.Write(ref _compiledHexRuleCount, snapshot.Count(rule => rule.IsHexRule));
        Volatile.Write(ref _invalidCompiledRuleCount, snapshot.Count(rule => rule.IsInvalid));
        var invalidRule = snapshot.FirstOrDefault(rule => rule.IsInvalid);
        if (invalidRule?.CompileError is not null)
        {
            RecordRuleEvaluationError(invalidRule.CompileError);
        }

        RaiseStatusChanged();
    }

    public void UpdateRuleMode(LogRuleMatchMode mode)
    {
        var normalized = mode == LogRuleMatchMode.Hex
            ? LogRuleMatchMode.Hex
            : LogRuleMatchMode.Terminal;
        lock (_inputAdmissionGate)
        {
            if (_plan.Mode == normalized) return;
            Volatile.Write(ref _plan, new RulePlan(_plan.Rules, normalized, new object()));
        }
        RaiseStatusChanged();
    }

    public void UpdateContextSettings(EventContextSettings contextSettings)
    {
        ArgumentNullException.ThrowIfNull(contextSettings);

        Volatile.Write(ref _contextSettings, NormalizeContextSettings(contextSettings));
        RaiseStatusChanged();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_disposed && _detectorTask is null)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await StopCurrentAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifecycleGate.WaitAsync(CancellationToken.None);
        try
        {
            await StopCurrentAsync(CancellationToken.None);
            if (_contextArchive is not null) await _contextArchive.DisposeAsync();
        }
        finally
        {
            // StopAsync may already be queued by the worker's final notification.
            _lifecycleGate.Release();
        }
    }

    private async Task StopCurrentAsync(CancellationToken cancellationToken)
    {
        var detectorTask = _detectorTask;

        if (detectorTask is null)
        {
            SetRunning(false);
            return;
        }

        _input.Writer.TryComplete();

        if (detectorTask is not null)
        {
            try
            {
                await detectorTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        _events.Writer.TryComplete();
        _sequenceTriggerEvents.Writer.TryComplete();
        _completedContexts.Writer.TryComplete();
        _cancellation?.Dispose();
        _cancellation = null;
        _detectorTask = null;
        SetRunning(false);
    }

    private async Task ProcessEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var input in _input.Reader.ReadAllAsync(cancellationToken))
            {
                var line = input.Line;
                _inputMemory.Release(line);
                Interlocked.Decrement(ref _pendingInputLineCount);
                if (line.IsRxStreamBoundary)
                {
                    // Process reconnect and input loss in queue order, after all earlier matches.
                    Statistics.BreakIntervals();
                    MatcherFor(line).BeginLine(line, input.Plan.Rules, input.Plan.Mode, input.Plan.Scope);
                    continue;
                }
                IArchivedLogLine? contextLine = null;
                if (CaptureEventDetails && !line.IsPartialRxTerminator)
                {
                    contextLine = await ArchiveContextLineAsync(line, cancellationToken);
                    if (contextLine is not null) CaptureAfterContext(contextLine);
                    else CompletePendingContextCaptures();
                }

                var captureContextForNewEvents = !IsContextCaptureOverloadActive;
                // One rule snapshot per input, even across asynchronous context
                // writes. The common no-match case needs no iterator or list.
                var (rules, activeMode, scope) = input.Plan;
                MatcherFor(line).BeginLine(line, rules, activeMode, scope);
                IReadOnlyList<LogLine>? beforeContext = null;
                foreach (var rule in rules)
                {
                    var detectedEvent = DetectMatch(input, rule, activeMode, captureContextForNewEvents, ref beforeContext);
                    if (detectedEvent is null) continue;

                    if (DetectedEventRoutingPolicy.RequiresGeneralEventDelivery(detectedEvent))
                    {
                        var reserved = _eventMemory.TryReserve(detectedEvent);
                        if (!reserved || !_events.Writer.TryWrite(detectedEvent))
                        {
                            if (reserved) _eventMemory.Release(detectedEvent);
                            Interlocked.Increment(ref _droppedOutputEventCount);
                        }
                    }

                    if (IsCurrent(detectedEvent) && detectedEvent.Direction == LogDirection.Rx &&
                        !string.IsNullOrWhiteSpace(detectedEvent.TriggerSequenceName) &&
                        !_sequenceTriggerEvents.Writer.TryWrite(detectedEvent))
                    {
                        // Preserve the first pending control request. Further matches are intentionally
                        // coalesced until the trigger observer accepts it.
                        Interlocked.Increment(ref _coalescedSequenceTriggerCount);
                    }

                    if (detectedEvent.ShowInEventList)
                    {
                        // A streaming match may prepend an earlier suffix to its
                        // display text. Evidence stores the actual received row;
                        // the preceding original row is already in before-context.
                        var source = contextLine;
                        if (line.IsPartialRxTerminator && detectedEvent.SourceLine is { } completedLine)
                            source = await ArchiveContextLineAsync(completedLine, cancellationToken);
                        if (source is not null)
                        {
                            var captureEvent = new DetectedEvent(detectedEvent.Timestamp, detectedEvent.RuleName,
                                detectedEvent.Keyword, detectedEvent.Direction, string.Empty,
                                beforeContextLines: detectedEvent.BeforeContextLines, id: detectedEvent.Id,
                                trayNotificationEnabled: detectedEvent.TrayNotificationEnabled,
                                soundNotificationEnabled: detectedEvent.SoundNotificationEnabled,
                                popupNotificationEnabled: detectedEvent.PopupNotificationEnabled,
                                notificationCooldownSeconds: detectedEvent.NotificationCooldownSeconds,
                                showInEventList: detectedEvent.ShowInEventList, triggerSequenceName: detectedEvent.TriggerSequenceName,
                                buildMessageSegments: false, archivedSource: source);
                            StartContextCapture(captureEvent);
                        }
                        else Interlocked.Increment(ref _contextCaptureFailedCount);
                    }
                }

                if (contextLine is not null) AddBeforeContext(contextLine);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError($"Event detector failed: {ex.Message}");
        }
        finally
        {
            // Close input before draining so a failed worker cannot retain new logs.
            _input.Writer.TryComplete();
            try
            {
                CompletePendingContextCaptures();
            }
            catch (Exception ex)
            {
                ReportError($"Event context finalization failed: {ex.Message}");
            }
            finally
            {
                while (_input.Reader.TryRead(out var abandoned))
                {
                    _inputMemory.Release(abandoned.Line);
                    Interlocked.Decrement(ref _pendingInputLineCount);
                    Interlocked.Increment(ref _droppedInputLineCount);
                }

                _beforeContextBuffer.Clear();
                _streamingMatcher.Reset();
                _externalMatcher.Reset();
                _pendingContextCaptures.Clear();
                SetActivePendingContextCount();
                UpdateContextCaptureOverloadState();
                SetRunning(false);
                _events.Writer.TryComplete();
                _sequenceTriggerEvents.Writer.TryComplete();
                _completedContexts.Writer.TryComplete();
            }
        }
    }

    private DetectedEvent? DetectMatch(DetectorInput input, LogRuleMatcher.CompiledEventRule rule,
        LogRuleMatchMode activeMode, bool captureContextForNewEvents, ref IReadOnlyList<LogLine>? beforeContext)
    {
        var line = input.Line;
        bool isMatch;
        string? matchError;
        LogLine matchedLine;
        try
        {
            isMatch = MatcherFor(line).IsMatch(line, rule, activeMode, out matchedLine, out matchError, _hexSamples);
        }
        catch (Exception ex)
        {
            RecordRuleEvaluationError($"Rule evaluation failed: {FormatRuleName(rule.Rule)} ({ex.Message})");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(matchError))
        {
            RecordRuleEvaluationError(matchError);
            return null;
        }

        if (!isMatch) return null;

        var sourceRule = rule.Rule;
        IReadOnlyList<LogLine> eventBeforeContext = Array.Empty<LogLine>();
        // Keep notification, trigger and evidence delivery at one per
        // matching record, even when statistics count many matches.
        var matchCount = 0;
        if (_hexSamples.Count == 0)
        {
            Statistics.Record(sourceRule, line.Timestamp, input.StatisticsGeneration);
            matchCount = 1;
        }
        foreach (var sample in _hexSamples)
        {
            Statistics.Record(sourceRule, sample.Timestamp, input.StatisticsGeneration, sample.Count);
            matchCount += sample.Count;
        }
        var includeDetails = CaptureEventDetails && sourceRule.ShowInEventList;
        if (includeDetails)
        {
            beforeContext ??= captureContextForNewEvents
                ? new ArchivedLogLines(_beforeContextBuffer.ToArray())
                : Array.Empty<LogLine>();
            eventBeforeContext = beforeContext;
        }

        if (sourceRule.Mode == LogRuleMatchMode.Hex)
        {
            RecordHexRuleMatch(sourceRule, matchedLine);
        }

        var at = DateTimeOffset.Now;
        var name = string.IsNullOrWhiteSpace(sourceRule.Name) ? sourceRule.Keyword : sourceRule.Name;
        Interlocked.Add(ref _detectedEventCount, matchCount);
        lock (_stateGate) _lastHit = new LastHit(at, name, line.DirectionText, matchedLine.DisplayText);
        // Counts and the diagnostic summary need no GUID, evidence, raw payload
        // or channel entry. Preserve independent RX triggers and notifications.
        if (!includeDetails && !sourceRule.TrayNotificationEnabled && !sourceRule.SoundNotificationEnabled &&
            !sourceRule.PopupNotificationEnabled &&
            (line.IsExternalInput || line.Direction != LogDirection.Rx || string.IsNullOrWhiteSpace(sourceRule.TriggerSequenceName)))
            return null;

        var buildMessageSegments = includeDetails;
        var matchRanges = buildMessageSegments
            ? EventMatchRangeResolver.Resolve(matchedLine, sourceRule)
            : Array.Empty<TextMatchRange>();

        var detectedEvent = new DetectedEvent(
            at,
            name,
            sourceRule.Keyword,
            line.Direction,
            matchedLine.DisplayText,
            matchedLine,
            eventBeforeContext,
            trayNotificationEnabled: sourceRule.TrayNotificationEnabled,
            soundNotificationEnabled: sourceRule.SoundNotificationEnabled,
            popupNotificationEnabled: sourceRule.PopupNotificationEnabled,
            notificationCooldownSeconds: sourceRule.NotificationCooldownSeconds,
            showInEventList: includeDetails,
            // External requests are already being sent by the bridge.
            // Never reflect them into another device command.
            triggerSequenceName: line.IsExternalInput ? null : sourceRule.TriggerSequenceName,
            matchRanges: matchRanges,
            matchForegroundColor: sourceRule.HighlightColor,
            matchBackgroundColor: sourceRule.BackgroundColor,
            buildMessageSegments: buildMessageSegments, contextError: _contextArchiveFailure)
        { ActionScope = input.Plan.Scope };
        return detectedEvent;
    }

    private async Task<IArchivedLogLine?> ArchiveContextLineAsync(LogLine line, CancellationToken token)
    {
        if (_contextArchiveFailure is not null) return null;
        try { return await _contextArchive!.AppendAsync(line, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _contextArchiveFailure = ex.Message;
            _beforeContextBuffer.Clear();
            Interlocked.Increment(ref _contextCaptureFailedCount);
            ReportError("Event context archival failed; event matching continues, context is incomplete: " + ex.Message);
            return null;
        }
    }

    private void RecordRuleEvaluationError(string message)
    {
        var safeMessage = string.IsNullOrWhiteSpace(message)
            ? "Rule evaluation failed."
            : message.Trim();
        Interlocked.Increment(ref _ruleEvaluationErrorCount);

        var changed = false;
        lock (_stateGate)
        {
            if (!string.Equals(_lastRuleEvaluationError, safeMessage, StringComparison.Ordinal))
            {
                _lastRuleEvaluationError = safeMessage;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStatusChanged();
        }
    }

    private void RecordHexRuleMatch(EventRule rule, LogLine line)
    {
        var ruleName = FormatRuleName(rule);
        var bytes = line.RawBytes.AsSpan();
        var prefix = bytes[..Math.Min(bytes.Length, _previewBytes.Length)];
        var length = Math.Min(bytes.Length, _previewBytes.Length + 1);
        var changed = false;
        lock (_stateGate)
        {
            if (!string.Equals(_lastHexRuleMatchName, ruleName, StringComparison.Ordinal) ||
                _previewLength != length || !prefix.SequenceEqual(_previewBytes.AsSpan(0, prefix.Length)))
            {
                _lastHexRuleMatchName = ruleName;
                prefix.CopyTo(_previewBytes);
                _previewLength = length;
                _lastHexRuleMatchBytesPreview = null;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStatusChanged();
        }
    }

    private void AddBeforeContext(IArchivedLogLine line)
    {
        _beforeContextBuffer.Enqueue(line);
        var contextSettings = Volatile.Read(ref _contextSettings);
        var capacity = Math.Max(0, contextSettings.BeforeContextLines);
        while (_beforeContextBuffer.Count > capacity)
        {
            _beforeContextBuffer.Dequeue();
        }
    }

    private void CaptureAfterContext(IArchivedLogLine line)
    {
        if (_pendingContextCaptures.Count == 0)
        {
            UpdateContextCaptureOverloadState();
            return;
        }

        var changed = false;
        var pendingCount = _pendingContextCaptures.Count;
        Interlocked.Increment(ref _contextCaptureScanLineCount);
        Interlocked.Add(ref _contextCaptureEntriesVisited, pendingCount);
        UpdateMax(ref _maxContextCaptureScanCount, pendingCount);

        var writeIndex = 0;
        for (var readIndex = 0; readIndex < pendingCount; readIndex++)
        {
            var capture = _pendingContextCaptures[readIndex];
            capture.AddAfterLine(line);
            if (capture.IsComplete)
            {
                changed = true;
                QueueCompletedContextCapture(capture);
                continue;
            }

            if (writeIndex != readIndex)
            {
                _pendingContextCaptures[writeIndex] = capture;
            }

            writeIndex++;
        }

        if (writeIndex < pendingCount)
        {
            _pendingContextCaptures.RemoveRange(writeIndex, pendingCount - writeIndex);
        }

        if (changed)
        {
            SetActivePendingContextCount();
        }

        UpdateContextCaptureOverloadState();
    }

    private void StartContextCapture(DetectedEvent detectedEvent)
    {
        UpdateContextCaptureOverloadState();
        Interlocked.Increment(ref _contextCapturesStartedCount);
        if (IsContextCaptureOverloadActive)
        {
            Interlocked.Increment(ref _contextCaptureOverloadSkippedCount);
            QueueCompletedContextCapture(new EventContextCapture(
                detectedEvent,
                Array.Empty<LogLine>(),
                beforeContextLineLimit: 0,
                afterContextLineLimit: 0));
            return;
        }

        var contextSettings = Volatile.Read(ref _contextSettings);

        var capture = new EventContextCapture(
            detectedEvent,
            detectedEvent.BeforeContextLines,
            contextSettings.BeforeContextLines,
            contextSettings.AfterContextLines);

        if (capture.IsComplete)
        {
            QueueCompletedContextCapture(capture);
            return;
        }

        if (_pendingContextCaptures.Count >= MaxPendingContextCaptures)
        {
            Interlocked.Increment(ref _contextCaptureDroppedCount);
            ReportError("Too many pending event context captures. Dropped event context capture.");
            return;
        }

        _pendingContextCaptures.Add(capture);
        SetActivePendingContextCount();
        UpdateContextCaptureOverloadState();
        RaiseStatusChanged();
    }

    private void CompletePendingContextCaptures()
    {
        if (_pendingContextCaptures.Count == 0)
        {
            SetActivePendingContextCount();
            UpdateContextCaptureOverloadState();
            return;
        }

        foreach (var capture in _pendingContextCaptures)
        {
            capture.Error ??= _contextArchiveFailure;
            QueueCompletedContextCapture(capture);
        }

        _pendingContextCaptures.Clear();
        SetActivePendingContextCount();
        UpdateContextCaptureOverloadState();
    }

    private void QueueCompletedContextCapture(EventContextCapture capture)
    {
        QueueCompletedContextUpdate(capture);
        Interlocked.Increment(ref _contextCapturesCompletedCount);
        RaiseStatusChanged();
    }

    private void QueueCompletedContextUpdate(EventContextCapture capture)
    {
        var context = capture.ToDetectedEventContext();
        var reserved = _contextMemory.TryReserve(context);
        if (reserved && _completedContexts.Writer.TryWrite(context))
        {
            return;
        }

        if (reserved) _contextMemory.Release(context);
        Interlocked.Increment(ref _contextCaptureFailedCount);
        ReportError("Event context UI queue is full. Dropped event context UI update.");
    }

    private void ReportError(string message)
    {
        Interlocked.Increment(ref _errorCount);
        lock (_stateGate)
        {
            _lastError = message;
        }

        SafeRaiseError(message);
        RaiseStatusChanged();
    }

    private void SetRunning(bool isRunning, bool clearLastError = false)
    {
        lock (_stateGate)
        {
            _isRunning = isRunning;
            if (clearLastError)
            {
                _lastError = null;
            }
        }

        RaiseStatusChanged();
    }

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                _lastError = $"EventDetector StatusChanged subscriber failed: {ex.Message}";
            }
        }
    }

    private void SafeRaiseError(string message)
    {
        try
        {
            Error?.Invoke(this, message);
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                _lastError = $"EventDetector Error subscriber failed: {ex.Message}";
            }
        }
    }

    private void SetActivePendingContextCount()
    {
        Volatile.Write(ref _activePendingContextCount, _pendingContextCaptures.Count);
    }

    private void UpdateContextCaptureOverloadState()
    {
        var pendingCount = _pendingContextCaptures.Count;
        var currentlyActive = IsContextCaptureOverloadActive;
        var shouldBeActive = currentlyActive
            ? pendingCount > ContextCaptureOverloadLowWatermarkValue
            : pendingCount >= ContextCaptureOverloadHighWatermarkValue;
        if (shouldBeActive == currentlyActive)
        {
            return;
        }

        Volatile.Write(ref _isContextCaptureOverloadActive, shouldBeActive ? 1 : 0);
        Interlocked.Increment(ref _contextCaptureOverloadTransitionCount);
        Interlocked.Exchange(
            ref _lastContextCaptureOverloadTransitionUtcTicks,
            DateTimeOffset.UtcNow.UtcTicks);
        RaiseStatusChanged();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static EventContextSettings NormalizeContextSettings(EventContextSettings settings)
    {
        return new EventContextSettings
        {
            BeforeContextLines = Math.Clamp(settings.BeforeContextLines, 0, 1_000),
            AfterContextLines = Math.Clamp(settings.AfterContextLines, 0, 1_000)
        };
    }

    private static EventRule CloneEventRule(EventRule rule)
    {
        return new EventRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            MatchDirection = rule.MatchDirection,
            HighlightColor = rule.HighlightColor,
            TrayNotificationEnabled = rule.TrayNotificationEnabled,
            SoundNotificationEnabled = rule.SoundNotificationEnabled,
            PopupNotificationEnabled = rule.PopupNotificationEnabled,
            NotificationCooldownSeconds = rule.NotificationCooldownSeconds
        };
    }

    private static string FormatRuleName(EventRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Name))
        {
            return rule.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(rule.Keyword)
            ? "(unnamed)"
            : rule.Keyword.Trim();
    }

    private static Channel<DetectorInput> CreateInputQueue()
    {
        return Channel.CreateBounded<DetectorInput>(new BoundedChannelOptions(InputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    private static Channel<DetectedEvent> CreateEventQueue()
    {
        return Channel.CreateBounded<DetectedEvent>(new BoundedChannelOptions(OutputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    }

    private static Channel<DetectedEvent> CreateSequenceTriggerQueue()
    {
        return Channel.CreateBounded<DetectedEvent>(new BoundedChannelOptions(SequenceTriggerQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    }

    private static Channel<DetectedEventContext> CreateEventContextQueue()
    {
        return Channel.CreateBounded<DetectedEventContext>(new BoundedChannelOptions(OutputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        var current = Volatile.Read(ref target);
        while (candidate > current)
        {
            var previous = Interlocked.CompareExchange(ref target, candidate, current);
            if (previous == current)
            {
                return;
            }

            current = previous;
        }
    }

    private sealed class EventContextCapture
    {
        private readonly List<IArchivedLogLine> _afterContextLines;

        public EventContextCapture(
            DetectedEvent detectedEvent,
            IReadOnlyList<LogLine> beforeContextLines,
            int beforeContextLineLimit,
            int afterContextLineLimit)
        {
            Event = detectedEvent;
            BeforeContextLines = beforeContextLines;
            BeforeContextLineLimit = Math.Max(0, beforeContextLineLimit);
            AfterContextLineLimit = Math.Max(0, afterContextLineLimit);
            _afterContextLines = new List<IArchivedLogLine>(AfterContextLineLimit);
        }

        public DetectedEvent Event { get; }
        public string? Error { get; set; }

        public IReadOnlyList<LogLine> BeforeContextLines { get; }

        public IReadOnlyList<LogLine> AfterContextLines => new ArchivedLogLines(_afterContextLines);

        public int BeforeContextLineLimit { get; }

        public int AfterContextLineLimit { get; }

        public bool IsComplete => _afterContextLines.Count >= AfterContextLineLimit;

        public void AddAfterLine(IArchivedLogLine line)
        {
            if (IsComplete)
            {
                return;
            }

            _afterContextLines.Add(line);
        }

        public DetectedEventContext ToDetectedEventContext()
        {
            return new DetectedEventContext(
                Event,
                BeforeContextLines,
                new ArchivedLogLines(_afterContextLines.ToArray()),
                BeforeContextLineLimit,
                AfterContextLineLimit,
                DateTimeOffset.Now, Error);
        }
    }
}

using System.Globalization;
using System.Text;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class LogTextBatch
{
    public LogTextBatch(string appendedText, int trimCharacterCount, int lineCount, long endDisplayedLineCount,
        long? firstRetainedLineId = null)
    {
        AppendedText = appendedText;
        TrimCharacterCount = trimCharacterCount;
        LineCount = lineCount;
        EndDisplayedLineCount = endDisplayedLineCount;
        FirstRetainedLineId = firstRetainedLineId;
    }

    public string AppendedText { get; }

    // Remove this prefix from the combined previous + appended display text.
    public int TrimCharacterCount { get; }

    public int LineCount { get; }

    public long EndDisplayedLineCount { get; }

    // Apply after appending: the removed prefix may include this batch's lines.
    public long? FirstRetainedLineId { get; }

    public bool IsPrefixTrimOnly => LineCount == 0 && FirstRetainedLineId.HasValue;
}

public readonly record struct VisibleLogSearchLine(
    long LineId,
    string FullText,
    int PayloadStart,
    LogDirection Direction = LogDirection.System,
    long? TimestampUnixMilliseconds = null)
{
    public string PayloadText => FullText[PayloadStart..];
}

public sealed partial class LogViewModel : ViewModelBase
{
    // Rule snapshots are shared by all lines received under the same rule version.
    private readonly record struct RetainedLogLine(
        long LineId,
        LogLine Line,
        LogRuleMatcher.CompiledHighlightRule[] HighlightRules,
        string HighlightPrefix = "", string FilterPrefix = "", long PreviousRxPosition = 0,
        LogRuleMatcher.CompiledHighlightRule? TerminalLineHighlight = null, long TerminalLineStart = 0,
        RegexPrefix RegexPrefix = default, bool ContinuesRxLine = false, byte[]? HexPrefix = null,
        bool FilterLineMatched = false, LogRuleMatcher.CompiledHighlightRule[]? FilterLineRules = null,
        LogRuleMatchMode FilterLineMode = LogRuleMatchMode.Terminal)
    {
        // Immutable receipt-time suffixes survive screen eviction/reformatting.
        // Their size is bounded by keyword lengths and the retained byte budget.
        public long EstimatedBytes => LogViewMemoryPolicy.EstimateRetainedBytes(Line) +
            (HexPrefix?.Length ?? 0) + RegexPrefix.StorageBytes + 2L * HighlightPrefix.Length +
            (ReferenceEquals(HighlightPrefix, FilterPrefix) ? 0 : 2L * FilterPrefix.Length);
    }

    private readonly record struct PreparedRuleLine(RetainedLogLine Source, LogLine Line,
        LogRuleMatcher.CompiledHighlightRule? Highlight, bool Visible, bool BreakBefore, string MatchPrefix,
        byte[]? HexMatchPrefix = null);

    private const string AnsiReset = "\u001b[0m";
    private const int SnapshotPreallocationMaxChars = 64 * 1024 * 1024;
    private const int ReusableBatchChars = 32 * 1024;
    private StringBuilder? _liveBuilder;
    private const string AnsiBracketBlue = "\u001b[38;2;207;232;255m";
    private const string AnsiCyan = "\u001b[36m";
    private const string AnsiGreen = "\u001b[32m";
    private const string AnsiGray = "\u001b[90m";
    private const string AnsiBackgroundContrastForegroundCode = "38;5;16";
    private const string XtermLineIdentityOscPrefix = "\u001b]777;";
    private const string XtermOscTerminator = "\u0007";
    private struct VisibleLine(string displayText, string searchText, int payloadStart, long id, long timestamp, LogDirection direction, bool hasLineEnding)
    {
        public string DisplayText = displayText;
        public string SearchText = searchText;
        public readonly int PayloadStart = payloadStart;
        public int Length = displayText.Length + (hasLineEnding ? Environment.NewLine.Length : 0);
        public bool HasLineEnding = hasLineEnding;
        public bool IsHexPayload;
        public byte IdentityLength;
        public readonly long Id = id;
        public readonly long Timestamp = timestamp;
        public readonly LogDirection Direction = direction;
    }

    private int _capacity;
    private readonly RetainedHistory _retainedLines = new();
    // 1 starts a line; 2 starts one with a restored hidden prefix. -1 appends
    // a visible RX fragment; 0 is hidden. Positive entries each count as ONE line.
    private static sbyte LineContribution(LogLine projected, LogLine source) =>
        ReferenceEquals(projected, source) ? (sbyte)1 : (sbyte)2;

    private Queue<sbyte> _retainedVisibleLineContributions = new();
    private VisibleHistory _visibleLines = new();
    private LogRuleMatcher.CompiledHighlightRule[] _highlightRules = Array.Empty<LogRuleMatcher.CompiledHighlightRule>();
    internal LogRuleMatcher.CompiledHighlightRule[] CurrentHighlights => Volatile.Read(ref _highlightRules);
    private LogRuleMatcher.CompiledHighlightRule[] _viewFilters = Array.Empty<LogRuleMatcher.CompiledHighlightRule>();
    private bool _showTimestampInLogView = true;
    private bool _showRxTxDirectionPrefixInLogView = true;
    private TimestampDisplayFormat _timestampDisplayFormat = TimestampDisplayFormat.DateTimeMilliseconds;
    private RxDisplayMode _rxDisplayMode = RxDisplayMode.Terminal;
    private bool _partialRxVisualLineActive;
    private int _partialRxVisualLength;
    private StringBuilder? _partialRxDisplayBuilder;
    private StringBuilder? _partialRxSearchableBuilder;
    private VisibleHistory.Slot? _partialRxLine;
    private bool _partialRxLineDirty;
    private long _displayedLineCount;
    private long _droppedVisibleLineCount;
    private long _droppedPendingLineCount;
    private long _highlightedLineCount;
    private long _xtermFormattingErrorCount;
    private long _viewFilterMatchErrorCount;
    private string? _lastRuleEvaluationError;
    public string? LastRuleEvaluationError
    {
        get => _lastRuleEvaluationError;
        private set => SetProperty(ref _lastRuleEvaluationError, value);
    }
    private long _visibleCharacterCount;
    private long _maxRetainedLineCountSeen;
    private long _partialRxAppendInPlaceCount;
    private int _compiledTerminalRuleCount;
    private int _compiledHexRuleCount;
    private int _invalidCompiledRuleCount;
    private long _nextLineId;

    public LogViewModel(int capacity) : this(capacity, LogViewMemoryPolicy.Default) { }

    public event EventHandler<LogTextBatch>? TextBatchAppended;

    public event EventHandler? TextCleared;

    public event EventHandler? TextRebuilt;

    public long DisplayedLineCount
    {
        get => _displayedLineCount;
        private set => SetProperty(ref _displayedLineCount, value);
    }

    public long DroppedVisibleLineCount
    {
        get => _droppedVisibleLineCount;
        private set => SetProperty(ref _droppedVisibleLineCount, value);
    }

    public long DroppedPendingLineCount
    {
        get => _droppedPendingLineCount;
        private set => SetProperty(ref _droppedPendingLineCount, value);
    }

    public long HighlightedLineCount
    {
        get => _highlightedLineCount;
        private set => SetProperty(ref _highlightedLineCount, value);
    }

    public long XtermFormattingErrorCount
    {
        get => _xtermFormattingErrorCount;
        private set => SetProperty(ref _xtermFormattingErrorCount, value);
    }

    public long ViewFilterMatchErrorCount
    {
        get => _viewFilterMatchErrorCount;
        private set => SetProperty(ref _viewFilterMatchErrorCount, value);
    }

    public int CurrentVisibleLineCount => _visibleLines.Count;

    public int FilteredVisibleLineCount => _visibleLines.Count;

    public int TotalRetainedLineCount => _retainedLines.Count;

    public int Capacity => _capacity;

    public long VisibleCharacterCount
    {
        get => _visibleCharacterCount;
        private set => SetProperty(ref _visibleCharacterCount, value);
    }

    public long MaxRetainedLineCountSeen
    {
        get => _maxRetainedLineCountSeen;
        private set => SetProperty(ref _maxRetainedLineCountSeen, value);
    }

    public bool PartialRxVisualLineActive => _partialRxVisualLineActive;

    public int PartialRxVisualLength => _partialRxVisualLength;

    public long PartialRxAppendInPlaceCount => Interlocked.Read(ref _partialRxAppendInPlaceCount);

    public int CompiledTerminalRuleCount => _compiledTerminalRuleCount;

    public int CompiledHexRuleCount => _compiledHexRuleCount;

    public int InvalidCompiledRuleCount => _invalidCompiledRuleCount;

    public void SetCapacity(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be greater than zero.");
        }

        if (_capacity == capacity)
        {
            return;
        }

        var shrinking = capacity < _capacity;
        _visibleRebuildVersion++;
        _capacity = capacity;
        var version = _visibleRebuildVersion;
        var trimmed = TrimRetainedLinesToCapacity(out var trimCharacters);
        DroppedVisibleLineCount += trimmed;
        if (shrinking) TrimScreenStorageCapacity();
        OnPropertyChanged(nameof(Capacity));
        RaiseVisibleCountProperties();
        NotifyPrefixTrim(trimmed, version, trimCharacters);
    }

    private void TrimScreenStorageCapacity()
    {
        _retainedLines.TrimExcess();
        _retainedVisibleLineContributions.TrimExcess();
        _visibleLines.TrimExcess();
        _device.Lines.TrimExcess();
        _external.Lines.TrimExcess();
    }

    internal long FirstRetainedVisibleLineId => _visibleLines.TryPeek(out var first) ? first.Id : _nextLineId + 1;

    private void NotifyPrefixTrim(int trimmed, long version, int trimCharacters = 0)
    {
        if (trimmed == 0) return;
        if (version != _visibleRebuildVersion) TextRebuilt?.Invoke(this, EventArgs.Empty);
        else TextBatchAppended?.Invoke(this, new LogTextBatch(string.Empty, trimCharacters, 0,
            DisplayedLineCount, FirstRetainedVisibleLineId));
    }

    public void SetHighlightRules(IEnumerable<HighlightRule> highlightRules)
    {
        Volatile.Write(ref _highlightRules, highlightRules.Select(LogRuleMatcher.Compile).ToArray());
        _compiledTerminalRuleCount = _highlightRules.Count(rule => rule.IsTerminalRule);
        _compiledHexRuleCount = _highlightRules.Count(rule => rule.IsHexRule);
        _invalidCompiledRuleCount = _highlightRules.Count(rule => rule.IsInvalid);
        OnPropertyChanged(nameof(CompiledTerminalRuleCount));
        OnPropertyChanged(nameof(CompiledHexRuleCount));
        OnPropertyChanged(nameof(InvalidCompiledRuleCount));
    }

    public void SetShowTimestampInLogView(bool showTimestamp)
    {
        if (_showTimestampInLogView == showTimestamp)
        {
            return;
        }

        _showTimestampInLogView = showTimestamp;
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void SetShowRxTxDirectionPrefixInLogView(bool showDirectionPrefix)
    {
        if (_showRxTxDirectionPrefixInLogView == showDirectionPrefix)
        {
            return;
        }

        _showRxTxDirectionPrefixInLogView = showDirectionPrefix;
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void SetTimestampDisplayFormat(TimestampDisplayFormat timestampDisplayFormat)
    {
        timestampDisplayFormat = NormalizeTimestampDisplayFormat(timestampDisplayFormat);
        if (_timestampDisplayFormat == timestampDisplayFormat)
        {
            return;
        }

        _timestampDisplayFormat = timestampDisplayFormat;
        if (!_showTimestampInLogView) return;
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void SetRxDisplayMode(RxDisplayMode mode, bool clearExisting = false)
    {
        mode = NormalizeRxDisplayMode(mode);

        if (_rxDisplayMode == mode)
        {
            return;
        }

        _rxDisplayMode = mode;
        if (clearExisting)
        {
            Clear();
            return;
        }
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void SetViewFilter(HighlightRule? viewFilter)
    {
        SetViewFilters(viewFilter is null ? [] : [viewFilter]);
    }

    public void SetViewFilters(IEnumerable<HighlightRule> viewFilters)
    {
        CancelPendingViewFilter();
        _viewFilters = viewFilters.Select(LogRuleMatcher.Compile).ToArray();
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshVisibleFormatting()
    {
        RebuildVisibleLinesFromRetained();
        TextRebuilt?.Invoke(this, EventArgs.Empty);
    }

    public void AddRange(IReadOnlyList<LogLine> lines)
    {
        if (lines.Count != 0) AddStream(lines, omitDelta: false);
    }

    internal int AddStream(IEnumerable<LogLine> lines, bool omitDelta)
    {
        var count = 0;
        // Borrow only for this synchronous projection. A reentrant append
        // cannot overwrite this batch. Never cache an oversized HEX buffer.
        var builder = omitDelta ? null : _liveBuilder ?? new StringBuilder(4096);
        if (builder is not null) _liveBuilder = null;
        var highlightedLines = 0;
        var formattingErrors = 0;
        var appendedVisibleLineCount = 0;
        var memoryDropped = 0;
        var memoryTrimCharacters = 0;
        var versionBeforeTrim = _visibleRebuildVersion;
        foreach (var line in lines)
        {
            count++;
            var stream = StreamFor(line);
            var retainedLine = new RetainedLogLine(++_nextLineId, line, line.Receipt?.Highlights ?? _highlightRules,
                PreviousRxPosition: stream.Highlight.LastRxPosition, ContinuesRxLine: stream.Highlight.PreviousRxPartial);
            var prepared = PrepareRuleLine(retainedLine, captureContext: true, appendedText: builder);
            var terminalHighlight = stream.Capture();
            retainedLine = prepared.Source;
            var retainedBytes = retainedLine.EstimatedBytes;
            if (retainedBytes > _memoryPolicy.RetainedBytes)
            {
                // Matchers keep their small suffix, but a screen-rejected
                // fragment must not return through the filter's display buffer.
                if (line.Direction == LogDirection.Rx)
                {
                    stream.TerminalLine.DiscardPendingPrefix();
                    stream.HexLine.DiscardPendingPrefix();
                }
                if (line.Direction == LogDirection.Rx && (prepared.BreakBefore || !line.IsPartialRxSegment))
                    CompleteActivePartialRxVisualLine(builder);
                memoryDropped++;
                continue;
            }
            var evicted = ReserveScreenMemory(retainedLine, out var trimmedCharacters, builder);
            memoryTrimCharacters += trimmedCharacters;
            if (evicted > 0)
            {
                memoryDropped += evicted;
                prepared = RestoreEvictedMatchPrefix(prepared);
                // A trim can rebuild both projections. Rebind the row to
                // the live stream before retaining any visible slot.
                stream = StreamFor(line);
                if (line.Direction == LogDirection.Rx) _lastRx = stream;
                RestoreTerminalHighlightContext(stream, terminalHighlight);
            }
            _retainedLines.Enqueue(retainedLine);
            _retainedMemoryBytes += retainedBytes;
            TrackPendingFilterLine(retainedLine);
            sbyte visibleContribution = 0;
            if (prepared.BreakBefore && CompleteActivePartialRxVisualLine(builder))
                appendedVisibleLineCount++;
            if (prepared.Line.IsPartialRxTerminator)
            {
                if (CompleteActivePartialRxVisualLine(builder))
                {
                    appendedVisibleLineCount++;
                }

                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            if (!prepared.Visible)
            {
                if (line.Direction == LogDirection.Rx && !line.IsPartialRxSegment &&
                    CompleteActivePartialRxVisualLine(builder)) appendedVisibleLineCount++;
                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            if (ShouldMergePartialRxVisually(line) ||
                (line.Direction == LogDirection.Rx && !prepared.BreakBefore && _partialRxVisualLineActive))
            {
                var formattedPartial = FormatPartialRxVisibleSegment(prepared.Line, prepared.Highlight);
                if (BreakLongScreenLine(formattedPartial.DisplayLine.Length, formattedPartial.SearchableLine.Length, builder))
                {
                    appendedVisibleLineCount++;
                    formattedPartial = FormatPartialRxVisibleSegment(prepared.Line, prepared.Highlight);
                }
                if (formattedPartial.IsHighlighted) highlightedLines++;
                if (formattedPartial.HasFormattingError)
                {
                    formattingErrors++;
                }

                if (_partialRxVisualLineActive && _visibleLines.Count > 0)
                {
                    AppendPartialRxVisualSegment(
                        formattedPartial.DisplayLine,
                        formattedPartial.SearchableLine,
                        retainedLine.LineId,
                        prepared.Line,
                        builder);
                    Interlocked.Increment(ref _partialRxAppendInPlaceCount);
                    visibleContribution = -1;
                }
                else
                {
                    AddVisibleLine(
                        formattedPartial.DisplayLine,
                        formattedPartial.SearchableLine,
                        formattedPartial.PayloadStart,
                        retainedLine.LineId,
                        prepared.Line,
                        appendedText: builder);
                    BeginActivePartialRxVisualLine();
                    _partialRxVisualLength = formattedPartial.RawTextLength;
                    visibleContribution = LineContribution(prepared.Line, line);
                }

                appendedVisibleLineCount++;
                if (!line.IsPartialRxSegment && CompleteActivePartialRxVisualLine(builder))
                    appendedVisibleLineCount++;
                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            if (CompleteActivePartialRxVisualLine(builder))
            {
                appendedVisibleLineCount++;
            }

            var formatted = FormatVisibleLine(prepared.Line, prepared.Highlight);
            if (formatted.HasFormattingError)
            {
                formattingErrors++;
            }

            AddVisibleLine(
                formatted.DisplayLine,
                formatted.SearchableLine,
                formatted.PayloadStart,
                retainedLine.LineId,
                prepared.Line,
                hasLineEnding: true,
                appendedText: builder);
            appendedVisibleLineCount++;
            visibleContribution = LineContribution(prepared.Line, line);

            if (formatted.IsHighlighted)
            {
                highlightedLines++;
            }

            _retainedVisibleLineContributions.Enqueue(visibleContribution);
        }

        if (count == 0) return 0;
        var retainedCount = _retainedLines.Count;
        if (retainedCount > MaxRetainedLineCountSeen)
        {
            MaxRetainedLineCountSeen = retainedCount;
        }

        var droppedCount = TrimRetainedLinesToCapacity(out var trimCharacterCount);
        trimCharacterCount += memoryTrimCharacters;

        DisplayedLineCount += count;
        DroppedVisibleLineCount += droppedCount + memoryDropped;
        HighlightedLineCount += highlightedLines;
        XtermFormattingErrorCount += formattingErrors;
        RaiseVisibleCountProperties();

        if (versionBeforeTrim != _visibleRebuildVersion)
        {
            // Only exceptional projection changes (e.g. an expired restored
            // filter prefix) need a snapshot. Ordinary eviction removes a prefix.
            TextRebuilt?.Invoke(this, EventArgs.Empty);
        }
        else if (builder is not null && (appendedVisibleLineCount > 0 || builder.Length > 0 || trimCharacterCount > 0))
        {
            TextBatchAppended?.Invoke(this, new LogTextBatch(builder.ToString(), trimCharacterCount,
                Math.Max(1, appendedVisibleLineCount), DisplayedLineCount,
                trimCharacterCount > 0 ? FirstRetainedVisibleLineId : null));
        }
        if (builder is { Capacity: <= ReusableBatchChars }) _liveBuilder = builder.Clear();
        return count;
    }

    // Freeze the logical range on the UI thread before opening the picker.
    public IReadOnlyList<LogLine> GetRetainedLinesSnapshot() => _retainedLines.CaptureLines();

    public string GetVisibleTextSnapshot()
    {
        if (_visibleLines.Count == 0)
        {
            return string.Empty;
        }

        FlushActivePartialRxLineToNodes();

        var estimatedCapacity = (int)Math.Min(
            SnapshotPreallocationMaxChars,
            Math.Max(0, VisibleCharacterCount));
        var builder = new StringBuilder(estimatedCapacity);
        foreach (var line in _visibleLines)
        {
            builder.Append(line.DisplayText);
            if (line.HasLineEnding) builder.Append(Environment.NewLine);
        }

        return builder.ToString();
    }

    public string GetXtermTextSnapshot()
    {
        if (_visibleLines.Count == 0)
        {
            return string.Empty;
        }

        FlushActivePartialRxLineToNodes();
        var estimatedCapacity = (int)Math.Min(
            SnapshotPreallocationMaxChars,
            Math.Max(0, VisibleCharacterCount + ((long)_visibleLines.Count * 40)));
        var builder = new StringBuilder(estimatedCapacity);
        foreach (var line in _visibleLines)
        {
            AppendXtermLineIdentity(builder, line.Id, line.Timestamp);
            builder.Append(line.DisplayText);
            if (line.HasLineEnding) builder.Append(Environment.NewLine);
        }
        return builder.ToString();
    }

    public IReadOnlyList<string> GetVisibleSearchLinesSnapshot()
    {
        FlushActivePartialRxLineToNodes();
        return _visibleLines.Select(line => line.SearchText).ToArray();
    }

    public IReadOnlyList<VisibleLogSearchLine> GetVisibleSearchContentSnapshot()
    {
        FlushActivePartialRxLineToNodes();
        return _visibleLines.Capture();
    }

    public bool TryGetSearchLine(LogLine source, out VisibleLogSearchLine searchLine)
    {
        ArgumentNullException.ThrowIfNull(source);
        FlushActivePartialRxLineToNodes();
        var targetLineId = FindSourceLineId(source);
        if (targetLineId > 0)
        {
            foreach (var visible in _visibleLines)
            {
                if (visible.Id == targetLineId)
                {
                    searchLine = new VisibleLogSearchLine(
                        visible.Id, visible.SearchText, visible.PayloadStart, visible.Direction, visible.Timestamp);
                    return true;
                }
            }
        }

        searchLine = default;
        return false;
    }

    private long FindSourceLineId(LogLine source)
    {
        long activePartialLineId = 0;
        using var contributions = _retainedVisibleLineContributions.GetEnumerator();
        foreach (var page in _retainedLines)
        for (var index = page.Start; index < page.End; index++)
        {
            var retained = page.Source(index);
            if (!contributions.MoveNext())
            {
                return 0;
            }

            var contribution = contributions.Current;
            var completedPartialLineId = retained.Line.IsPartialRxTerminator ? activePartialLineId : 0;
            if (contribution > 0)
            {
                activePartialLineId = ShouldMergePartialRxVisually(retained.Line)
                    ? retained.LineId
                    : 0;
            }
            else if (retained.Line.IsPartialRxTerminator)
            {
                activePartialLineId = 0;
            }

            // Streaming rule matches can carry a new LogLine with the retained
            // tail prepended. Its sequence and exact metadata still identify
            // the source fragment without guessing from message text.
            var hasSameIdentity = source.SequenceNumber is { } sequence &&
                retained.Line.RxStreamId == source.RxStreamId &&
                retained.Line.SequenceNumber == sequence &&
                retained.Line.Direction == source.Direction &&
                retained.Line.ContentMode == source.ContentMode &&
                retained.Line.Timestamp == source.Timestamp;
            if (!ReferenceEquals(retained.Line, source) && !hasSameIdentity)
            {
                continue;
            }

            if (contribution > 0) return retained.LineId;
            if (activePartialLineId > 0 && contribution < 0) return activePartialLineId;
            // A completed-line regex event uses the terminator's identity.
            return completedPartialLineId;
        }
        return 0;
    }

    public void AddPendingDropCount(int droppedCount)
    {
        if (droppedCount <= 0)
        {
            return;
        }

        DroppedPendingLineCount += droppedCount;
    }

    public void Clear(bool clearTerminalWhenEmpty = false)
    {
        _visibleRebuildVersion++;
        ResetRuleStreams();
        if (_retainedLines.Count == 0 &&
            _visibleLines.Count == 0)
        {
            // Console echo can precede the first retained RX or complete TX.
            if (clearTerminalWhenEmpty) TextCleared?.Invoke(this, EventArgs.Empty);
            return;
        }

        _retainedLines.Clear();
        _retainedMemoryBytes = 0;
        _retainedVisibleLineContributions.Clear();
        _visibleLines.Clear();
        TrimScreenStorageCapacity();
        _visibleCharacterCount = 0;
        _partialRxVisualLineActive = false;
        _partialRxVisualLength = 0;
        ClearActivePartialRxBuilders();
        RaiseVisibleCountProperties();
        TextCleared?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildVisibleLinesFromRetained(CancellationToken cancellationToken = default)
    {
        // Re-admit immutable references while formatting so a hidden history
        // cannot allocate its entire expanded projection before being trimmed.
        var retained = _retainedLines.Capture();
        var device = _device;
        var external = _external;
        _retainedLines.Clear();
        _retainedMemoryBytes = 0;
        _visibleRebuildVersion++;
        ResetRuleStreams();
        _visibleLines.Clear();
        _retainedVisibleLineContributions.Clear();
        _visibleCharacterCount = 0;
        _partialRxVisualLineActive = false;
        _partialRxVisualLength = 0;
        ClearActivePartialRxBuilders();

        AppendRebuiltLines(retained, cancellationToken);
        DroppedVisibleLineCount += TrimScreenMemoryAfterRebuild();
        RestoreLiveStream(_device, device);
        RestoreLiveStream(_external, external);
        RaiseVisibleCountProperties();
    }

    private void AppendRebuiltLines(IEnumerable<RetainedLogLine> lines, CancellationToken cancellationToken)
    {
        var formattingErrors = 0;
        foreach (var retainedLine in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = retainedLine.Line;
            var evicted = ReserveScreenMemory(retainedLine, out _);
            DroppedVisibleLineCount += evicted;
            _retainedLines.Enqueue(retainedLine);
            _retainedMemoryBytes += retainedLine.EstimatedBytes;
            sbyte visibleContribution = 0;
            var prepared = PrepareRuleLine(retainedLine);
            if (evicted > 0) prepared = RestoreEvictedMatchPrefix(prepared);
            if (prepared.BreakBefore) CompleteActivePartialRxVisualLine();
            if (prepared.Line.IsPartialRxTerminator)
            {
                CompleteActivePartialRxVisualLine();
                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            if (!prepared.Visible)
            {
                if (line.Direction == LogDirection.Rx && !line.IsPartialRxSegment)
                    CompleteActivePartialRxVisualLine();
                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            if (ShouldMergePartialRxVisually(line) ||
                (line.Direction == LogDirection.Rx && !prepared.BreakBefore && _partialRxVisualLineActive))
            {
                var formattedPartial = FormatPartialRxVisibleSegment(prepared.Line, prepared.Highlight);
                if (BreakLongScreenLine(formattedPartial.DisplayLine.Length, formattedPartial.SearchableLine.Length))
                    formattedPartial = FormatPartialRxVisibleSegment(prepared.Line, prepared.Highlight);
                if (formattedPartial.HasFormattingError)
                {
                    formattingErrors++;
                }

                if (_partialRxVisualLineActive && _visibleLines.Count > 0)
                {
                    AppendPartialRxVisualSegment(
                        formattedPartial.DisplayLine,
                        formattedPartial.SearchableLine,
                        retainedLine.LineId,
                        prepared.Line);
                    visibleContribution = -1;
                }
                else
                {
                    AddVisibleLine(
                        formattedPartial.DisplayLine,
                        formattedPartial.SearchableLine,
                        formattedPartial.PayloadStart,
                        retainedLine.LineId,
                        prepared.Line);
                    BeginActivePartialRxVisualLine();
                    _partialRxVisualLineActive = true;
                    _partialRxVisualLength = formattedPartial.RawTextLength;
                    visibleContribution = LineContribution(prepared.Line, line);
                }

                if (!line.IsPartialRxSegment) CompleteActivePartialRxVisualLine();
                _retainedVisibleLineContributions.Enqueue(visibleContribution);
                continue;
            }

            CompleteActivePartialRxVisualLine();
            var formatted = FormatVisibleLine(prepared.Line, prepared.Highlight);
            if (formatted.HasFormattingError)
            {
                formattingErrors++;
            }

            AddVisibleLine(
                formatted.DisplayLine,
                formatted.SearchableLine,
                formatted.PayloadStart,
                retainedLine.LineId,
                prepared.Line,
                hasLineEnding: true);
            _retainedVisibleLineContributions.Enqueue(LineContribution(prepared.Line, line));
        }

        XtermFormattingErrorCount += formattingErrors;
        if (_retainedLines.Count > MaxRetainedLineCountSeen)
        {
            MaxRetainedLineCountSeen = _retainedLines.Count;
        }
    }

    private int TrimRetainedLinesToCapacity(out int trimCharacterCount, bool preserveRuleState = false)
    {
        var droppedCount = 0;
        var removedVisibleLineCount = 0;
        var previousVisibleCharacterCount = VisibleCharacterCount;
        var projectedVisibleCharacterCount = previousVisibleCharacterCount;
        using var visibleLines = _visibleLines.GetEnumerator();
        var needsRebuild = _retainedVisibleLineContributions.Count != _retainedLines.Count;
        var trimMaySplitPartialLine = false;
        // Keep the retained prefix on a complete visual-line boundary. If the
        // capacity falls inside a partial RX group, discard the rest of that
        // oldest group instead of rebuilding every retained line.
        while (_retainedLines.Count > _capacity || NeedsMemoryTrim(projectedVisibleCharacterCount) ||
               (trimMaySplitPartialLine && _retainedLines.Count > 0))
        {
            if (_retainedLines.Count <= _capacity && !NeedsMemoryTrim(projectedVisibleCharacterCount) &&
                trimMaySplitPartialLine &&
                _retainedVisibleLineContributions.Count > 0 &&
                _retainedVisibleLineContributions.Peek() > 0 &&
                // A restored prefix belongs to the fragment being evicted.
                // Trim that visual group as a unit when a newer one exists.
                // Preserve the final match even if its prefix just expired.
                (_retainedVisibleLineContributions.Peek() == 1 ||
                 _visibleLines.Count - removedVisibleLineCount <= 1))
            {
                needsRebuild |= _retainedVisibleLineContributions.Peek() == 2;
                trimMaySplitPartialLine = false;
                break;
            }

            var removed = _retainedLines.Dequeue();
            var removedLine = removed.Line;
            _retainedMemoryBytes -= removed.EstimatedBytes;
            var visibleContribution = _retainedVisibleLineContributions.Count > 0
                ? _retainedVisibleLineContributions.Dequeue()
                : 0;

            droppedCount++;
            removedVisibleLineCount += visibleContribution > 0 ? 1 : 0;
            if (visibleContribution > 0 && visibleLines.MoveNext())
                projectedVisibleCharacterCount -= visibleLines.Current.Length;
            if (removedLine.IsPartialRxSegment)
            {
                trimMaySplitPartialLine = true;
            }
            else if (removedLine.IsPartialRxTerminator || visibleContribution > 0)
            {
                trimMaySplitPartialLine = false;
            }
        }

        if (droppedCount > 0)
        {
            // Hidden normal lines do not end the visual partial line. Only a
            // terminator or another visible line proves a safe trim boundary.
            needsRebuild |= trimMaySplitPartialLine && _retainedLines.Count > 0;

            if (!needsRebuild)
            {
                for (var index = 0; index < removedVisibleLineCount; index++)
                {
                    if (!RemoveFirstVisibleLine())
                    {
                        needsRebuild = true;
                        break;
                    }
                }
            }

            if (needsRebuild)
            {
                var device = (_device.Highlight, _device.Filter);
                var external = (_external.Highlight, _external.Filter);
                if (preserveRuleState)
                {
                    (_device.Highlight, _device.Filter) = (new(), new());
                    (_external.Highlight, _external.Filter) = (new(), new());
                }
                RebuildVisibleLinesFromRetained();
                if (preserveRuleState)
                {
                    (_device.Highlight, _device.Filter) = device;
                    (_external.Highlight, _external.Filter) = external;
                }
            }
        }

        trimCharacterCount = (int)Math.Min(
            int.MaxValue,
            Math.Max(0, previousVisibleCharacterCount - VisibleCharacterCount));
        return droppedCount;
    }

    private bool RemoveFirstVisibleLine()
    {
        if (!_visibleLines.TryDequeue(out var removedLine))
        {
            return false;
        }

        _visibleCharacterCount = Math.Max(0, _visibleCharacterCount - removedLine.Length);
        _device.Forget(removedLine.Id);
        _external.Forget(removedLine.Id);
        if (_partialRxLine?.Id == removedLine.Id)
        {
            _partialRxVisualLineActive = false;
            _partialRxVisualLength = 0;
            ClearActivePartialRxBuilders();
        }

        return true;
    }

    private void RaiseVisibleCountProperties()
    {
        OnPropertyChanged(nameof(CurrentVisibleLineCount));
        OnPropertyChanged(nameof(FilteredVisibleLineCount));
        OnPropertyChanged(nameof(TotalRetainedLineCount));
        OnPropertyChanged(nameof(VisibleCharacterCount));
        OnPropertyChanged(nameof(PartialRxVisualLineActive));
        OnPropertyChanged(nameof(PartialRxVisualLength));
        OnPropertyChanged(nameof(PartialRxAppendInPlaceCount));
    }

    private bool IsHexPayload(LogLine source) => _rxDisplayMode == RxDisplayMode.Hex && source.Direction switch
    {
        LogDirection.Rx => source.RawBytes is { Length: > 0 } bytes && bytes.Length <= _memoryPolicy.HexPreviewBytes,
        LogDirection.Tx => source.ContentMode == LogRuleMatchMode.Hex && source.Text.Length <= _memoryPolicy.PreviewCharacters,
        _ => false
    };

    private void AddVisibleLine(
        string displayLine,
        string searchableLine,
        int payloadStart,
        long lineId,
        LogLine source,
        bool hasLineEnding = false,
        StringBuilder? appendedText = null)
    {
        var timestampUnixMilliseconds = source.Timestamp.ToUnixTimeMilliseconds();
        var line = new VisibleLine(displayLine, searchableLine, payloadStart, lineId, timestampUnixMilliseconds,
            source.Direction, hasLineEnding) { IsHexPayload = IsHexPayload(source) };
        // Reuse the exact tag length when we already have a live delta.
        // Hidden rows need only its size, never a second copy of the text.
        if (appendedText is not null)
        {
            var start = appendedText.Length;
            AppendXtermLineIdentity(appendedText, lineId, timestampUnixMilliseconds);
            line.IdentityLength = checked((byte)(appendedText.Length - start));
            appendedText.Append(displayLine);
            if (hasLineEnding) appendedText.Append(Environment.NewLine);
        }
        else
        {
            Span<char> tag = stackalloc char[64];
            line.IdentityLength = checked((byte)XtermSnapshot.WriteHeader(tag, lineId, timestampUnixMilliseconds));
        }
        _visibleLines.Enqueue(line);
        _visibleCharacterCount += line.Length;
        if (source.Direction == LogDirection.Rx) _lastRx!.Lines.Enqueue(_visibleLines.Last);
    }

    private static void AppendXtermLineIdentity(StringBuilder builder, long lineId, long timestamp) =>
        builder.Append(CultureInfo.InvariantCulture, $"{XtermLineIdentityOscPrefix}{lineId},{timestamp}{XtermOscTerminator}");

    private void BeginActivePartialRxVisualLine()
    {
        // Most RX lines finish in one fragment. Keep their immutable strings
        // and allocate continuation builders only when another fragment arrives.
        ClearActivePartialRxBuilders();
        _partialRxLine = _visibleLines.Last;
        _partialRxVisualLineActive = true;
    }

    private void EnsureActivePartialRxBuilders()
    {
        if (_partialRxDisplayBuilder is not null &&
            _partialRxSearchableBuilder is not null &&
            _partialRxLine is not null)
        {
            return;
        }

        if (_visibleLines.Count == 0)
        {
            return;
        }

        _partialRxLine = _visibleLines.Last;
        ref readonly var line = ref _visibleLines.LastLine;
        _partialRxDisplayBuilder = new StringBuilder(line.DisplayText);
        _partialRxSearchableBuilder = ReferenceEquals(line.DisplayText, line.SearchText)
            ? _partialRxDisplayBuilder : new StringBuilder(line.SearchText);
    }

    private void FlushActivePartialRxLineToNodes()
    {
        if (!_partialRxLineDirty ||
            _partialRxDisplayBuilder is null ||
            _partialRxSearchableBuilder is null ||
            _partialRxLine is not { } slot)
        {
            return;
        }

        ref var line = ref slot.Edit();
        line.DisplayText = _partialRxDisplayBuilder.ToString();
        line.SearchText = ReferenceEquals(_partialRxDisplayBuilder, _partialRxSearchableBuilder)
            ? line.DisplayText : _partialRxSearchableBuilder.ToString();
        _partialRxLineDirty = false;
    }

    private void ClearActivePartialRxBuilders()
    {
        _partialRxDisplayBuilder = null;
        _partialRxSearchableBuilder = null;
        _partialRxLine = null;
        _partialRxLineDirty = false;
    }

    private void AppendPartialRxVisualSegment(
        string displayText,
        string searchableText,
        long lineId,
        LogLine source,
        StringBuilder? appendedText = null)
    {
        if (_visibleLines.Count == 0)
        {
            AddVisibleLine(displayText, searchableText, 0, lineId, source, appendedText: appendedText);
            BeginActivePartialRxVisualLine();
            _partialRxVisualLength = searchableText.Length;
            return;
        }

        EnsureActivePartialRxBuilders();
        ref var last = ref _visibleLines.Last.Edit();
        last.IsHexPayload &= IsHexPayload(source);
        if (_partialRxDisplayBuilder is not null && _partialRxSearchableBuilder is not null)
        {
            // Color/bracket formatting can make the display diverge midway
            // through a line. Detach before appending either representation.
            if (ReferenceEquals(_partialRxDisplayBuilder, _partialRxSearchableBuilder) &&
                !ReferenceEquals(displayText, searchableText))
                _partialRxSearchableBuilder = new StringBuilder(_partialRxDisplayBuilder.Length)
                    .Append(_partialRxDisplayBuilder);
            _partialRxDisplayBuilder.Append(displayText);
            if (!ReferenceEquals(_partialRxDisplayBuilder, _partialRxSearchableBuilder))
                _partialRxSearchableBuilder.Append(searchableText);
            _partialRxLineDirty = true;
        }
        else
        {
            last.DisplayText += displayText;
            last.SearchText += searchableText;
        }

        last.Length += displayText.Length;
        _visibleCharacterCount += displayText.Length;
        _partialRxVisualLength += searchableText.Length;
        appendedText?.Append(displayText);
    }

    private bool CompleteActivePartialRxVisualLine(StringBuilder? appendedText = null)
    {
        if (!_partialRxVisualLineActive || _visibleLines.Count == 0)
        {
            _partialRxVisualLineActive = false;
            _partialRxVisualLength = 0;
            return false;
        }

        FlushActivePartialRxLineToNodes();
        ClearActivePartialRxBuilders();
        ref var last = ref _visibleLines.Last.Edit();
        last.HasLineEnding = true;
        last.Length += Environment.NewLine.Length;
        _visibleCharacterCount += Environment.NewLine.Length;
        appendedText?.Append(Environment.NewLine);
        _partialRxVisualLineActive = false;
        _partialRxVisualLength = 0;
        return true;
    }

    private bool ShouldMergePartialRxVisually(LogLine line)
    {
        return line.IsPartialRxSegment &&
            line.Direction == LogDirection.Rx;
    }

    private (string DisplayLine, string SearchableLine, int PayloadStart, int RawTextLength, bool HasFormattingError, bool IsHighlighted) FormatPartialRxVisibleSegment(
        LogLine line,
        LogRuleMatcher.CompiledHighlightRule? highlightRule)
    {
        try
        {
            var text = FormatDisplayText(line, _rxDisplayMode);
            if (_partialRxVisualLineActive)
            {
                if (_rxDisplayMode == RxDisplayMode.Hex && text.Length > 0)
                {
                    text = " " + text;
                }

                var searchableText = text;
                var formatted = FormatXtermDisplayLine(line, highlightRule, text, _rxDisplayMode, 0);
                return (formatted.Text, searchableText, 0, searchableText.Length,
                    formatted.HasFormattingError, formatted.IsHighlighted);
            }

            var searchableLine = FormatPlainSafeDisplayLine(
                line,
                _showTimestampInLogView,
                _showRxTxDirectionPrefixInLogView,
                _timestampDisplayFormat,
                _rxDisplayMode,
                out var payloadStart,
                formattedText: text);
            (var displayLine, var highlighted, var hasFormattingError) = FormatXtermDisplayLine(
                line,
                highlightRule,
                searchableLine,
                _rxDisplayMode,
                payloadStart);
            return (displayLine, searchableLine, payloadStart, text.Length, hasFormattingError, highlighted);
        }
        catch
        {
            var payloadStart = 0;
            var fallback = _partialRxVisualLineActive
                ? line.Text
                : FormatPlainSafeDisplayLine(
                    line,
                    _showTimestampInLogView,
                    _showRxTxDirectionPrefixInLogView,
                    _timestampDisplayFormat,
                    _rxDisplayMode,
                    out payloadStart);
            return (fallback, fallback, payloadStart, line.Text.Length, true, false);
        }
    }

    private (string DisplayLine, string SearchableLine, int PayloadStart, bool IsHighlighted, bool HasFormattingError) FormatVisibleLine(
        LogLine line,
        LogRuleMatcher.CompiledHighlightRule? highlightRule)
    {
        string displayLine;
        string searchableLine;
        int payloadStart;
        bool isHighlighted;
        bool hasFormattingError;
        try
        {
            searchableLine = FormatPlainSafeDisplayLine(
                line,
                _showTimestampInLogView,
                _showRxTxDirectionPrefixInLogView,
                _timestampDisplayFormat,
                _rxDisplayMode,
                out payloadStart);
            (displayLine, isHighlighted, hasFormattingError) = FormatXtermDisplayLine(
                line,
                highlightRule,
                searchableLine,
                _rxDisplayMode,
                payloadStart);
        }
        catch
        {
            searchableLine = FormatPlainSafeDisplayLine(
                line,
                _showTimestampInLogView,
                _showRxTxDirectionPrefixInLogView,
                _timestampDisplayFormat,
                _rxDisplayMode,
                out payloadStart);
            displayLine = searchableLine;
            isHighlighted = false;
            hasFormattingError = true;
        }

        return (displayLine, searchableLine, payloadStart, isHighlighted, hasFormattingError);
    }

    private LogRuleMatchMode ActiveRuleMode =>
        _rxDisplayMode == RxDisplayMode.Hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;

    private PreparedRuleLine PrepareRuleLine(RetainedLogLine retained, bool captureContext = false,
        StringBuilder? appendedText = null)
    {
        var stream = StreamFor(retained.Line);
        var sourceChanged = retained.Line.Direction == LogDirection.Rx && !ReferenceEquals(stream, _lastRx);
        if (sourceChanged) _lastRx = stream;
        var highlight = stream.Highlight.Evaluate(retained.Line, retained.HighlightRules, ActiveRuleMode,
            retained.HighlightPrefix, retained.LineId, retained.PreviousRxPosition, retained.RegexPrefix, retained.ContinuesRxLine, retained.HexPrefix);
        if (retained.Line.Direction == LogDirection.Rx &&
            stream.Rules is not null && !ReferenceEquals(stream.Rules, retained.HighlightRules))
        {
            if (RuleContinuity.ColorsOnly(stream.Rules, retained.HighlightRules))
            {
                var winner = Array.IndexOf(stream.Rules, stream.Winner);
                stream.Winner = winner < 0 ? null : retained.HighlightRules[winner];
                stream.Rules = retained.HighlightRules;
            }
            else highlight = highlight with { BreakBefore = true };
        }
        var filter = stream.Filter.Evaluate(retained.Line, _viewFilters, ActiveRuleMode,
            retained.FilterPrefix, retained.LineId, retained.PreviousRxPosition, retained.RegexPrefix, retained.ContinuesRxLine, retained.HexPrefix);
        var ruleError = highlight.Error ?? filter.Error;
        if (ruleError is not null && ruleError != LastRuleEvaluationError)
        {
            LastRuleEvaluationError = ruleError;
            ViewFilterMatchErrorCount++;
        }
        var lineHighlight = ResolveTerminalLineHighlight(retained, highlight, appendedText);
        if (captureContext)
            retained = retained with
            {
                RegexPrefix = highlight.RegexPrefix.Length >= filter.RegexPrefix.Length ? highlight.RegexPrefix : filter.RegexPrefix,
                HexPrefix = (highlight.HexContextPrefix?.Length ?? 0) >= (filter.HexContextPrefix?.Length ?? 0)
                    ? highlight.HexContextPrefix : filter.HexContextPrefix,
                HighlightPrefix = highlight.ContextPrefix,
                FilterPrefix = filter.ContextPrefix.Length > highlight.ContextPrefix.Length
                    ? filter.ContextPrefix : highlight.ContextPrefix,
                TerminalLineHighlight = retained.Line.Direction == LogDirection.Rx
                    ? lineHighlight : null,
                TerminalLineStart = retained.Line.Direction == LogDirection.Rx
                    ? stream.Start : 0
            };
        var visibleLine = retained.Line;
        var visible = _viewFilters.Length == 0 || filter.Rule is not null;
        var previouslyMatched = retained.FilterLineMatched && retained.FilterLineMode == ActiveRuleMode &&
            LogRuleMatcher.SameFilterConditions(retained.FilterLineRules, _viewFilters);
        if (ActiveRuleMode == LogRuleMatchMode.Hex && _viewFilters.Length > 0)
        {
            var hex = stream.HexLine.Evaluate(retained.Line, retained.LineId, retained.PreviousRxPosition,
                _retainedLines.TryPeek(out var first) ? first.LineId : retained.LineId, _viewFilters,
                filter.BreakBefore, filter.Rule is not null || previouslyMatched, filter.HexHiddenPrefix, _capacity,
                (int)Math.Min(_memoryPolicy.RetainedBytes, Math.Max(1, _memoryPolicy.ContinuousLineCharacters / 3)));
            visible = hex.Visible;
            visibleLine = HexRuleTail.WithPrefix(retained.Line, hex.Prefix);
        }
        else if (_viewFilters.Length > 0)
        {
            var terminal = stream.TerminalLine.Evaluate(retained.Line, retained.LineId, retained.PreviousRxPosition,
                _retainedLines.TryPeek(out var first) ? first.LineId : retained.LineId, _viewFilters,
                filter.BreakBefore, filter.Rule is not null || previouslyMatched, filter.HiddenPrefix, _capacity,
                (int)Math.Min(_memoryPolicy.RetainedBytes / 2, _memoryPolicy.ContinuousLineCharacters));
            visible = terminal.Visible;
            if (terminal.Prefix.Length > 0)
                visibleLine = retained.Line.IsPartialRxTerminator
                    ? StreamingHighlightRuleMatcher.WithCompletedText(retained.Line, terminal.Prefix + retained.Line.Text)
                    : StreamingHighlightRuleMatcher.WithText(retained.Line, terminal.Prefix + retained.Line.Text);
        }
        if (captureContext && _viewFilters.Length > 0 && visible && retained.Line.Direction == LogDirection.Rx)
            retained = retained with { FilterLineMatched = true, FilterLineRules = _viewFilters, FilterLineMode = ActiveRuleMode };
        return new(retained, visibleLine, lineHighlight, visible,
            sourceChanged || highlight.BreakBefore || (_viewFilters.Length > 0 && filter.BreakBefore), filter.MatchPrefix, filter.HexMatchPrefix);
    }

    private PreparedRuleLine RestoreEvictedMatchPrefix(PreparedRuleLine prepared) =>
        _viewFilters.Length == 0 ? prepared : ActiveRuleMode == LogRuleMatchMode.Hex
            ? prepared.HexMatchPrefix is not { Length: > 0 } ? prepared : prepared with
            { Line = HexRuleTail.WithPrefix(prepared.Source.Line, prepared.HexMatchPrefix), BreakBefore = true }
            : prepared.MatchPrefix.Length == 0 ? prepared : prepared with
        {
            Line = prepared.Source.Line.IsPartialRxTerminator
                ? StreamingHighlightRuleMatcher.WithCompletedText(prepared.Source.Line, prepared.MatchPrefix)
                : StreamingHighlightRuleMatcher.WithText(prepared.Source.Line, prepared.MatchPrefix + prepared.Source.Line.Text),
            BreakBefore = true
        };

    private static (string Text, bool IsHighlighted, bool HasFormattingError) FormatXtermDisplayLine(
        LogLine line,
        LogRuleMatcher.CompiledHighlightRule? matchedRule,
        string plainLine,
        RxDisplayMode rxDisplayMode,
        int payloadStart)
    {
        // System boundaries and diagnostics must remain visually neutral even when their text
        // happens to match a user highlight rule.
        if (line.Direction == LogDirection.System)
        {
            return ($"{AnsiGray}{plainLine}{AnsiReset}", false, false);
        }

        if (line.Direction == LogDirection.Mark)
        {
            return ($"{AnsiGreen}{plainLine}{AnsiReset}", true, false);
        }

        if (matchedRule is not null)
        {
            if (TryBuildAnsiColor(matchedRule.Rule, out var ruleColor))
            {
                if (!string.IsNullOrWhiteSpace(ruleColor))
                {
                    return ($"{ruleColor}{plainLine}{AnsiReset}", true, false);
                }

                return (plainLine, false, false);
            }

            return (plainLine, false, true);
        }

        if (NormalizeRxDisplayMode(rxDisplayMode) == RxDisplayMode.Terminal)
        {
            var baseColor = line.Direction == LogDirection.Tx
                ? AnsiCyan
                : null;
            if (TryFormatTerminalBracketGroups(plainLine, payloadStart, baseColor, out var bracketText))
            {
                return (bracketText, false, false);
            }
        }

        return line.Direction == LogDirection.Tx
            ? ($"{AnsiCyan}{plainLine}{AnsiReset}", false, false)
            : (plainLine, false, false);
    }

    private string FormatPlainSafeDisplayLine(
        LogLine line,
        bool showTimestamp,
        bool showRxTxDirectionPrefix,
        TimestampDisplayFormat timestampDisplayFormat,
        RxDisplayMode rxDisplayMode,
        out int payloadStart,
        string? formattedText = null)
    {
        var text = formattedText ?? FormatDisplayText(line, rxDisplayMode);
        var direction = showRxTxDirectionPrefix || line.Direction is not (LogDirection.Rx or LogDirection.Tx)
            ? line.DirectionText : string.Empty;
        // Only the final searchable line has to survive this call. No separate
        // timestamp, direction prefix or interpolated copy of the payload.
        Span<char> prefix = stackalloc char[64];
        var used = 0;
        if (showTimestamp)
        {
            prefix[used++] = '[';
            if (!line.Timestamp.LocalDateTime.TryFormat(prefix[used..], out var written,
                LogLine.GetTimestampFormatPattern(timestampDisplayFormat), CultureInfo.InvariantCulture))
                throw new InvalidOperationException("The log timestamp exceeds the prefix buffer.");
            used += written;
            prefix[used++] = ']';
            prefix[used++] = ' ';
        }
        if (direction.Length > 0)
        {
            direction.AsSpan().CopyTo(prefix[used..]);
            used += direction.Length;
            prefix[used++] = ' ';
        }
        payloadStart = used;
        return used == 0 ? text : string.Concat(prefix[..used], text.AsSpan());
    }

    private static bool TryFormatTerminalBracketGroups(
        string text,
        int payloadStart,
        string? baseColor,
        out string formatted)
    {
        formatted = text;
        var openIndex = text.IndexOf('[', Math.Clamp(payloadStart, 0, text.Length));
        if (openIndex < 0)
        {
            return false;
        }

        var closeIndex = text.IndexOf(']', openIndex + 1);
        if (closeIndex < 0)
        {
            return false;
        }

        var builder = new StringBuilder(text.Length + 64);
        if (!string.IsNullOrEmpty(baseColor))
        {
            builder.Append(baseColor);
        }

        var cursor = 0;
        while (openIndex >= 0 && closeIndex >= 0)
        {
            builder.Append(text, cursor, openIndex - cursor);
            builder.Append(AnsiBracketBlue);
            builder.Append(text, openIndex, closeIndex - openIndex + 1);
            builder.Append(AnsiReset);

            cursor = closeIndex + 1;
            if (!string.IsNullOrEmpty(baseColor) && cursor < text.Length)
            {
                builder.Append(baseColor);
            }

            openIndex = text.IndexOf('[', cursor);
            closeIndex = openIndex >= 0
                ? text.IndexOf(']', openIndex + 1)
                : -1;
        }

        builder.Append(text, cursor, text.Length - cursor);
        if (!string.IsNullOrEmpty(baseColor))
        {
            builder.Append(AnsiReset);
        }

        formatted = builder.ToString();
        return true;
    }

    private static TimestampDisplayFormat NormalizeTimestampDisplayFormat(TimestampDisplayFormat timestampDisplayFormat) =>
        Enum.IsDefined(timestampDisplayFormat)
            ? timestampDisplayFormat
            : TimestampDisplayFormat.DateTimeMilliseconds;

    private string FormatDisplayText(LogLine line, RxDisplayMode rxDisplayMode)
    {
        if (line.Direction != LogDirection.Rx)
        {
            return SanitizeForXtermText(_memoryPolicy.Preview(line.Text), preserveTabs: true);
        }

        return rxDisplayMode switch
        {
            RxDisplayMode.Hex when line.HasExactHexDisplay && line.RawBytes!.Length <= _memoryPolicy.HexPreviewBytes
                => line.DisplayText,
            RxDisplayMode.Hex => _memoryPolicy.HexPreview(line.RawBytes),
            _ => SanitizeForXtermText(_memoryPolicy.Preview(line.Text), preserveTabs: true)
        };
    }

    private static RxDisplayMode NormalizeRxDisplayMode(RxDisplayMode mode)
    {
        return mode == RxDisplayMode.Hex
            ? RxDisplayMode.Hex
            : RxDisplayMode.Terminal;
    }

    private static HighlightRule CloneHighlightRule(HighlightRule rule)
    {
        return new HighlightRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            UseAsViewFilter = rule.UseAsViewFilter,
            ForegroundColor = rule.ForegroundColor,
            BackgroundColor = rule.BackgroundColor,
            Priority = rule.Priority,
            MatchDirection = rule.MatchDirection
        };
    }

    private static bool TryBuildAnsiColor(HighlightRule rule, out string? ansiColor)
    {
        ansiColor = null;
        var colorCodes = new List<string>();

        if (!TryGetAnsiColorCode(rule.ForegroundColor, isBackground: false, out var foregroundCode))
        {
            return false;
        }

        if (!TryGetAnsiColorCode(rule.BackgroundColor, isBackground: true, out var backgroundCode))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(backgroundCode))
        {
            colorCodes.Add(string.IsNullOrWhiteSpace(foregroundCode)
                ? AnsiBackgroundContrastForegroundCode
                : foregroundCode);
            colorCodes.Add(backgroundCode);
        }
        else if (!string.IsNullOrWhiteSpace(foregroundCode))
        {
            colorCodes.Add(foregroundCode);
        }

        if (colorCodes.Count == 0)
        {
            return true;
        }

        ansiColor = $"\u001b[{string.Join(';', colorCodes)}m";
        return true;
    }

    private static bool TryGetAnsiColorCode(string? color, bool isBackground, out string? ansiCode)
    {
        ansiCode = null;
        if (string.IsNullOrWhiteSpace(color))
        {
            return true;
        }

        var normalizedColor = color.Trim().ToLowerInvariant();
        if (isBackground)
        {
            ansiCode = normalizedColor switch
            {
                "default" or "none" => null,
                "red" => "48;5;17",
                "orange" => "48;5;18",
                "green" => "48;5;19",
                "yellow" => "48;5;20",
                "blue" => "48;5;21",
                "magenta" => "48;5;22",
                "cyan" => "48;5;23",
                "white" => "48;5;24",
                "gray" or "grey" => "48;5;25",
                "black" => "48;5;26",
                _ => string.Empty
            };

            return ansiCode != string.Empty;
        }

        var foregroundCode = normalizedColor switch
        {
            "default" or "none" => null,
            "black" => "30",
            "red" => "31",
            "orange" => "38;5;208",
            "green" => "32",
            "yellow" => "33",
            "blue" => "34",
            "magenta" => "35",
            "cyan" => "36",
            "white" => "37",
            "gray" or "grey" => "90",
            "brightred" or "bright red" => "91",
            "brightgreen" or "bright green" => "92",
            "brightyellow" or "bright yellow" => "93",
            "brightblue" or "bright blue" => "94",
            "brightmagenta" or "bright magenta" => "95",
            "brightcyan" or "bright cyan" => "96",
            "brightwhite" or "bright white" => "97",
            _ => string.Empty
        };

        if (foregroundCode == string.Empty)
        {
            return false;
        }

        if (foregroundCode is null)
        {
            return true;
        }

        ansiCode = foregroundCode;
        return true;
    }

    private static string SanitizeForXtermText(string text, bool preserveTabs)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (!char.IsControl(ch) || (preserveTabs && ch == '\t'))
            {
                builder?.Append(ch);
                continue;
            }

            builder ??= new StringBuilder(text.Length + 8).Append(text, 0, i);
            AppendControlCharacter(builder, ch, preserveTabs);
        }

        return builder?.ToString() ?? text;
    }

    private static void AppendControlCharacter(StringBuilder builder, char ch, bool preserveTabs)
    {
        switch (ch)
        {
            case '\r':
                builder.Append("\\r");
                break;
            case '\n':
                builder.Append("\\n");
                break;
            case '\t':
                builder.Append(preserveTabs ? "\t" : "\\t");
                break;
            case '\u001b':
                builder.Append("\\x1B");
                break;
            default:
                builder.Append("\\x");
                builder.Append(((int)ch).ToString("X2", CultureInfo.InvariantCulture));
                break;
        }
    }
}

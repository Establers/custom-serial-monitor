using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// One instance per projection/worker. Literal Terminal/HEX RX keeps a bounded
// character/byte suffix. Regex keeps at most 16K characters
// until the logical RX line completes; longer lines are skipped.
internal sealed class StreamingHighlightRuleMatcher
{
    internal readonly record struct MatchResult(
        LogRuleMatcher.CompiledHighlightRule? Rule, string HiddenPrefix, bool BreakBefore,
        string ContextPrefix, string MatchPrefix, string RegexPrefix = "", string? Error = null,
        byte[]? HexContextPrefix = null, byte[]? HexHiddenPrefix = null, byte[]? HexMatchPrefix = null);

    // Every literal sees a suffix of the same RX stream. A rule may have less
    // history after a filter change, so share the text, not its valid length.
    private readonly Dictionary<LogRuleMatcher.CompiledHighlightRule, int> _tails = new();
    private string _literalTail = "";
    private readonly Dictionary<LogRuleMatcher.CompiledHighlightRule, byte[]> _hexTails = new();
    private int _hiddenBytes;
    private RegexLineBuffer _regexBuffer = new();
    private object? _rules;
    private LogRuleMatchMode _activeMode;
    private LogRuleMatchMode _contentMode;
    private long? _lastRxSequence;
    private bool _previousRxPartial;
    private int _hiddenCharacters;
    private long _lastRxPosition;
    private bool _afterBoundary;

    internal int RetainedCharacterCount => _regexBuffer.Length + _literalTail.Length;
    internal int RetainedByteCount => _hexTails.Values.Sum(tail => tail.Length);
    internal bool PreviousRxPartial => _previousRxPartial;
    internal long LastRxPosition => _lastRxPosition;

    public void Reset()
    {
        _tails.Clear();
        _literalTail = "";
        _hexTails.Clear();
        _hiddenBytes = 0;
        _regexBuffer.Reset();
        _rules = null;
        _lastRxSequence = null;
        _previousRxPartial = false;
        _hiddenCharacters = 0;
        _lastRxPosition = 0;
        _afterBoundary = false;
    }

    // A screen-only rejected record is absent from a filter worker's history.
    // Keep its live suffix when publishing, rebinding only identical patterns.
    // Unseen patterns cannot inherit stale context across that missing record.
    internal StreamingHighlightRuleMatcher WithLatestContext(
        StreamingHighlightRuleMatcher live, StreamingHighlightRuleMatcher highlight,
        LogRuleMatcher.CompiledHighlightRule[] rules, LogRuleMatchMode mode)
    {
        var latest = live._lastRxPosition >= highlight._lastRxPosition ? live : highlight;
        if (_lastRxPosition >= latest._lastRxPosition) return this;
        // Regex context is line-wide, independent of the pattern. A filter
        // without regex may have no buffer while highlighting kept the full
        // prefix (or the overflow marker) for the same input position.
        var regexSource = new[] { live, highlight }
            .Where(source => source._lastRxPosition == latest._lastRxPosition && source._activeMode == mode)
            .OrderByDescending(source => source._regexBuffer.Prefix.Length).FirstOrDefault();
        var result = new StreamingHighlightRuleMatcher
        {
            _rules = rules, _activeMode = mode, _contentMode = latest._contentMode,
            _lastRxSequence = latest._lastRxSequence, _previousRxPartial = latest._previousRxPartial,
            _lastRxPosition = latest._lastRxPosition,
            _regexBuffer = regexSource?._regexBuffer.Copy() ?? new(), _afterBoundary = latest._afterBoundary
        };
        if (result._previousRxPartial && result._regexBuffer.Prefix.Length == 0)
            result._regexBuffer.Invalidate();
        foreach (var source in new[] { live, highlight })
        {
            if (source._lastRxPosition != latest._lastRxPosition || source._activeMode != mode) continue;
            foreach (var rule in rules)
            foreach (var (previous, tail) in source._tails)
            {
                if (rule.IsTerminalRule && previous.IsTerminalRule &&
                    rule.Rule.Keyword == previous.Rule.Keyword &&
                    rule.Rule.CaseSensitive == previous.Rule.CaseSensitive &&
                    rule.Rule.UseRegex == previous.Rule.UseRegex)
                {
                    result._tails[rule] = tail;
                    if (tail > result._literalTail.Length) result._literalTail = source._literalTail[^tail..];
                }
            }
            foreach (var rule in rules)
            foreach (var (previous, tail) in source._hexTails)
                if (rule.IsHexRule && previous.IsHexRule && rule.HexPattern!.AsSpan().SequenceEqual(previous.HexPattern))
                    result._hexTails[rule] = tail;
        }
        result._hiddenCharacters = Math.Max(result._regexBuffer.Length, result._literalTail.Length);
        result._hiddenBytes = result._hexTails.Values.Select(tail => tail.Length).DefaultIfEmpty().Max();
        return result;
    }

    public MatchResult Evaluate(LogLine line,
        LogRuleMatcher.CompiledHighlightRule[] rules, LogRuleMatchMode activeMode,
        string retainedPrefix = "", long position = 0, long? previousRxPosition = null,
        string regexRetainedPrefix = "", bool continuesRxLine = false, byte[]? hexRetainedPrefix = null)
    {
        var isRx = line.Direction == LogDirection.Rx;
        var previousRxPartial = _previousRxPartial;
        if (line.IsRxStreamBoundary)
        {
            Reset();
            _afterBoundary = true;
            _lastRxPosition = position;
            return new(null, "", true, "", "");
        }
        var sequenceGap = _lastRxSequence is { } previous && line.SequenceNumber is { } current && current != previous + 1;
        var breakBefore = isRx && (!_previousRxPartial || _contentMode != line.ContentMode ||
            (previousRxPosition.HasValue && previousRxPosition.Value != _lastRxPosition) ||
            sequenceGap);
        var rulesChanged = !ReferenceEquals(_rules, rules) || _activeMode != activeMode;
        if (rulesChanged || breakBefore)
        {
            _tails.Clear();
            _literalTail = "";
            _hexTails.Clear();
            _hiddenBytes = 0;
            _regexBuffer.Reset();
            _hiddenCharacters = 0;
        }
        _rules = rules;
        _activeMode = activeMode;
        if (isRx)
        {
            _lastRxSequence = line.SequenceNumber;
            _contentMode = line.ContentMode;
            _previousRxPartial = line.IsPartialRxSegment && !line.IsPartialRxTerminator;
            _lastRxPosition = position;
        }
        var hasRegex = activeMode == LogRuleMatchMode.Terminal && rules.Any(r => r.Rule.UseRegex && r.Rule.Enabled);
        if (_afterBoundary && isRx) { _regexBuffer.Invalidate(); _afterBoundary = false; }
        if (hasRegex && (rulesChanged && previousRxPartial ||
            isRx && (sequenceGap || (breakBefore || rulesChanged) && continuesRxLine)) && regexRetainedPrefix.Length == 0)
            _regexBuffer.Invalidate();
        var bufferedPrefix = hasRegex && isRx ? _regexBuffer.Prefix : "";
        var regexPrefix = regexRetainedPrefix.Length > bufferedPrefix.Length ? regexRetainedPrefix : bufferedPrefix;
        var regexLine = hasRegex ? _regexBuffer.Append(line, regexRetainedPrefix) : null;
        // The compiled matcher only reads the text, direction and raw bytes.
        // All regex filters/highlights can share one completed logical line.
        var regexInput = regexLine is null || ReferenceEquals(regexLine, line.Text)
            ? line : WithCompletedText(line, regexLine);
        string? matchError = null;
        if (line.IsPartialRxTerminator) { _tails.Clear(); _literalTail = ""; _hexTails.Clear(); }

        LogRuleMatcher.CompiledHighlightRule? best = null;
        var prefix = string.Empty;
        var history = retainedPrefix.Length > _literalTail.Length ? retainedPrefix : _literalTail;
        string? combined = null;
        int contextLength = 0, nextLength = 0, matchedLength = 0, hiddenLength = 0;
        var matchPrefix = string.Empty;
        var maxRetainedLength = 0;
        byte[] hexContext = [], hexHidden = [], hexMatch = [];
        var maxRetainedBytes = 0;
        foreach (var rule in rules)
        {
            var source = rule.Rule;
            if (source.UseRegex)
            {
                maxRetainedLength = Math.Max(maxRetainedLength, _regexBuffer.Length);
                if (regexLine is null) continue;
                if (!LogRuleMatcher.IsMatch(regexInput, rule, activeMode, out var regexError))
                {
                    if (regexError is not null) matchError = source.Name + ": " + regexError;
                    continue;
                }
                if (best is null || source.Priority > best.Rule.Priority) best = rule;
                if (isRx)
                {
                    var tailLength = Math.Max(0, regexLine.Length - line.Text.Length);
                    var regexTail = regexLine[..tailLength];
                    if (regexTail.Length > matchPrefix.Length) matchPrefix = regexTail;
                    var hidden = Math.Min(regexTail.Length, _hiddenCharacters);
                    if (regexRetainedPrefix.Length > 0 && _hiddenCharacters == 0 && breakBefore) hidden = regexTail.Length;
                    if (hidden > prefix.Length) prefix = regexTail[^hidden..];
                }
                continue;
            }
            if (line.IsPartialRxTerminator) continue;
            if (isRx && activeMode == LogRuleMatchMode.Hex && rule.IsHexRule &&
                source.Enabled && source.MatchDirection != HighlightMatchDirection.TxOnly)
            {
                _hexTails.TryGetValue(rule, out var hexTail);
                var retainedLength = Math.Min(rule.HexPattern!.Length - 1, hexRetainedPrefix?.Length ?? 0);
                var restored = retainedLength > (hexTail?.Length ?? 0);
                if (restored) hexTail = HexRuleTail.Keep(hexRetainedPrefix!, retainedLength);
                if ((hexTail?.Length ?? 0) > hexContext.Length) hexContext = hexTail!;
                var bytes = line.RawBytes.AsSpan();
                if (line.IsPartialRxSegment)
                {
                    var next = HexRuleTail.Keep(hexTail, bytes, rule.HexPattern.Length - 1);
                    maxRetainedBytes = Math.Max(maxRetainedBytes, next.Length);
                    _hexTails[rule] = next;
                }
                else _hexTails.Remove(rule);
                var missing = HexRuleTail.MatchedPrefixLength(hexTail, bytes, rule.HexPattern);
                if (missing == 0 && bytes.IndexOf(rule.HexPattern) < 0) continue;
                if (best is null || source.Priority > best.Rule.Priority) best = rule;
                if (missing > hexMatch.Length) hexMatch = hexTail![^missing..];
                var hidden = restored ? missing : Math.Min(missing, _hiddenBytes);
                if (restored && missing > 0) breakBefore = true;
                if (hidden > hexHidden.Length) hexHidden = hexTail![^hidden..];
                continue;
            }
            if (isRx && activeMode == LogRuleMatchMode.Terminal && rule.IsTerminalRule &&
                source.Enabled && !string.IsNullOrWhiteSpace(source.Keyword) &&
                source.MatchDirection != HighlightMatchDirection.TxOnly)
            {
                _tails.TryGetValue(rule, out var previousLength);
                var limit = source.Keyword.Length - 1;
                var tailLength = Math.Max(previousLength, Math.Min(limit, retainedPrefix.Length));
                var restored = tailLength > previousLength;
                contextLength = Math.Max(contextLength, tailLength);
                combined ??= string.Concat(history, line.Text);
                var text = combined.AsSpan(history.Length - tailLength);
                var length = Math.Min(limit, text.Length);
                nextLength = Math.Max(nextLength, length);
                if (line.IsPartialRxSegment && length > 0) _tails[rule] = length;
                else
                    _tails.Remove(rule);
                var start = text.IndexOf(source.Keyword.AsSpan(), rule.TextComparison);
                if (start < 0) continue;
                var missing = Math.Max(0, tailLength - start);
                matchedLength = Math.Max(matchedLength, missing);
                hiddenLength = Math.Max(hiddenLength, restored ? missing : Math.Min(missing, _hiddenCharacters));
                if (restored && missing > 0) breakBefore = true;
            }
            else if (!LogRuleMatcher.IsMatch(line, rule, activeMode, out _))
                continue;
            if (best is null || source.Priority > best.Rule.Priority)
                best = rule;
        }

        if (isRx)
        {
            _literalTail = line.IsPartialRxSegment && nextLength > 0 ? combined![^nextLength..] : "";
            maxRetainedLength = Math.Max(maxRetainedLength, nextLength);
            if (matchedLength > matchPrefix.Length) matchPrefix = history[^matchedLength..];
            if (hiddenLength > prefix.Length) prefix = history[^hiddenLength..];
            _hiddenCharacters = best is null && line.IsPartialRxSegment
                ? (int)Math.Min(maxRetainedLength, (long)_hiddenCharacters + line.Text.Length) : 0;
            _hiddenBytes = best is null && line.IsPartialRxSegment
                ? (int)Math.Min(maxRetainedBytes, (long)_hiddenBytes + (line.RawBytes?.Length ?? 0)) : 0;
        }
        return new(best, prefix, breakBefore, history[^contextLength..], matchPrefix, regexPrefix, matchError,
            hexContext, hexHidden, hexMatch);
    }

    internal static LogLine WithCompletedText(LogLine line, string text) => new(
        line.Timestamp, line.Direction, text, line.RawBytes, line.SequenceNumber,
        contentMode: line.ContentMode, fileText: text);

    internal static LogLine WithText(LogLine line, string text) => new(
        line.Timestamp, line.Direction, text, line.RawBytes, line.SequenceNumber,
        line.IsPartialRxSegment, line.IsPartialRxTerminator, contentMode: line.ContentMode,
        fileText: line.FileText, isRxStreamBoundary: line.IsRxStreamBoundary);
}

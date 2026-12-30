using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Owned by the detector worker. Keep only keyword.Length - 1 characters per
// literal Terminal rule, so retained text alone cannot repeat a match. Regex
// uses a separate bounded buffer and evaluates only completed logical lines.
// HEX keeps pattern.Length - 1 bytes across fragments of the same RX group.
internal sealed class StreamingEventRuleMatcher
{
    private string _literalTail = "";
    private TerminalMatchWindow _window;
    private int _literalLimit;
    private bool _hasRegex;
    private readonly HexMatchWindow<LogRuleMatcher.CompiledEventRule> _hexTails = new();
    private int _hexLimit;
    internal int RetainedByteCount => _hexTails.RetainedBytes;
    private readonly RegexLineBuffer _regexBuffer = new();
    private LogLine? _regexLine;
    private object? _rules;
    private object? _scope;
    private LogRuleMatchMode _activeMode;
    private RulePosition _position;
    private bool _previousRxPartial;
    private bool _afterBoundary;

    public void Reset()
    {
        _literalTail = "";
        _window = default;
        _hexTails.Clear();
        _regexBuffer.Reset();
        _regexLine = null;
        _rules = null;
        _position = default;
        _scope = null;
        _previousRxPartial = false;
        _afterBoundary = false;
    }

    private void Include(LogRuleMatcher.CompiledEventRule rule)
    {
        if (!rule.Rule.Enabled || rule.Rule.MatchDirection == EventMatchDirection.TxOnly) return;
        if (rule.IsHexRule) { _hexLimit = Math.Max(_hexLimit, rule.HexPattern!.Length - 1); return; }
        if (!rule.IsTerminalRule) return;
        if (rule.Rule.UseRegex) _hasRegex = true;
        else if (!string.IsNullOrWhiteSpace(rule.Rule.Keyword))
            _literalLimit = Math.Max(_literalLimit, rule.Rule.Keyword.Length - 1);
    }

    public void BeginLine(LogLine line, object rules, LogRuleMatchMode activeMode, object? scope = null)
    {
        if (line.IsRxStreamBoundary) { Reset(); _afterBoundary = true; return; }
        scope ??= rules;
        if (!ReferenceEquals(_scope, scope) || _activeMode != activeMode)
        {
            _literalTail = "";
            _hexTails.Clear();
            _regexBuffer.Reset();
            if (_previousRxPartial) _regexBuffer.Invalidate();
            _hasRegex = false;
            _hexLimit = _literalLimit = 0;
            if (rules is LogRuleMatcher.CompiledEventRule single) Include(single);
            else if (rules is LogRuleMatcher.CompiledEventRule[] array)
                foreach (var rule in array) Include(rule);
        }
        else if (!ReferenceEquals(_rules, rules) && _rules is LogRuleMatcher.CompiledEventRule[] before &&
            rules is LogRuleMatcher.CompiledEventRule[] after)
            RuleContinuity.Rebind(_hexTails.Lengths, before, after);
        _scope = scope;
        _rules = rules;
        _activeMode = activeMode;
        _regexLine = line.Direction == LogDirection.Tx && activeMode == LogRuleMatchMode.Terminal
            ? TerminalMatchWindow.Complete(line, line.Text) : null;
        if (line.Direction != LogDirection.Rx) return;

        var sequenceGap = _position.HasGap(line);
        if (_position.Changed(line) || sequenceGap)
        {
            _literalTail = "";
            _hexTails.Clear();
            _regexBuffer.Reset();
            if ((_previousRxPartial && _position.Stream == line.RxStreamId) || sequenceGap) _regexBuffer.Invalidate();
        }
        if (line.IsPartialRxTerminator) { _literalTail = ""; _hexTails.Clear(); }
        if (_afterBoundary) { _regexBuffer.Invalidate(); _afterBoundary = false; }
        if (activeMode == LogRuleMatchMode.Terminal)
        {
            if (_hasRegex && _regexBuffer.Append(line) is { } text)
                _regexLine = TerminalMatchWindow.Complete(line, text);
            _window = new(_literalTail, line.Text);
            _literalTail = line.IsPartialRxSegment && _literalLimit > 0
                ? _window.Suffix(Math.Min(_literalLimit, _window.Length)) : "";
        }
        else _hexTails.Begin(line.RawBytes, line.IsPartialRxSegment ? _hexLimit : 0);
        _position = new(line);
        _previousRxPartial = line.IsPartialRxSegment && !line.IsPartialRxTerminator;
    }

    public bool IsMatch(LogLine line, LogRuleMatcher.CompiledEventRule rule,
        LogRuleMatchMode activeMode, out LogLine matchedLine, out string? error,
        List<(DateTimeOffset Timestamp, int Count)>? hexSamples = null)
    {
        hexSamples?.Clear();
        matchedLine = line;
        if (rule.Rule.UseRegex)
        {
            error = null;
            if (_regexLine is null) return false;
            matchedLine = _regexLine;
            return LogRuleMatcher.IsMatch(matchedLine, rule, activeMode, out error);
        }
        if (line.IsPartialRxTerminator)
        {
            error = null;
            return false;
        }

        var source = rule.Rule;
        if (activeMode == LogRuleMatchMode.Hex && rule.IsHexRule && source.Enabled &&
            (line.Direction == LogDirection.Rx && source.MatchDirection is EventMatchDirection.RxOnly or EventMatchDirection.Both ||
             line.Direction == LogDirection.Tx && source.MatchDirection is EventMatchDirection.TxOnly or EventMatchDirection.Both))
        {
            error = null;
            return MatchHex(line, rule, hexSamples, out matchedLine);
        }
        if (line.Direction != LogDirection.Rx || activeMode != LogRuleMatchMode.Terminal ||
            !rule.IsTerminalRule || !source.Enabled || string.IsNullOrWhiteSpace(source.Keyword) ||
            source.MatchDirection == EventMatchDirection.TxOnly)
            return LogRuleMatcher.IsMatch(line, rule, activeMode, out error);

        error = null;
        var length = Math.Min(source.Keyword.Length - 1, _window.PrefixLength);
        if (_window.Find(source.Keyword, rule.TextComparison, length) < 0) return false;
        matchedLine = _window.Evidence(line, length);
        return true;
    }

    private bool MatchHex(LogLine line, LogRuleMatcher.CompiledEventRule rule,
        List<(DateTimeOffset Timestamp, int Count)>? samples, out LogLine matchedLine)
    {
        var rx = line.Direction == LogDirection.Rx;
        var length = rx ? _hexTails.Lengths.GetValueOrDefault(rule) : 0;
        var bytes = line.RawBytes.AsSpan();
        var pattern = rule.HexPattern!;
        var fromPrefix = HexRuleTail.MatchedPrefixLength(_hexTails.Previous(length), bytes, pattern);
        var reads = line.HexReads;
        // At most one non-overlapping match can straddle this boundary.
        // Reserve its bytes and count it on the read that completes it.
        var offset = fromPrefix == 0 ? 0 : pattern.Length - fromPrefix;
        var matched = false;
        for (var i = 0; i < (reads?.Length ?? 1); i++)
        {
            // Use the line timestamp directly without a one-element array per rule.
            var read = reads is null ? new HexRead(bytes.Length, line.Timestamp) : reads[i];
            if (read.EndOffset < offset) continue;
            var count = CountMatches(bytes[..read.EndOffset], pattern, ref offset);
            if (!matched && fromPrefix > 0) count++;
            if (count == 0) continue;
            matched = true;
            samples?.Add((read.ReceivedAt, count));
        }

        if (rx)
        {
            var limit = matched ? bytes.Length - offset : pattern.Length - 1;
            _hexTails.Advance(rule, length, limit);
        }
        matchedLine = fromPrefix > 0 ? HexRuleTail.WithPrefix(line, _hexTails.Capture(length)) : line;
        return matched;
    }

    // Advance past every consumed byte. Only an incomplete, unmatched suffix
    // can start a match on the next read or across a streaming segment.
    private static int CountMatches(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> pattern, ref int offset)
    {
        if (pattern.Length == 1)
        {
            var hits = bytes[offset..].Count(pattern[0]);
            offset = bytes.Length;
            return hits;
        }

        var count = 0;
        while (offset <= bytes.Length - pattern.Length)
        {
            var index = bytes[offset..].IndexOf(pattern);
            if (index < 0) break;
            offset += index + pattern.Length;
            count++;
        }
        offset = Math.Max(offset, bytes.Length - pattern.Length + 1);
        return count;
    }
}

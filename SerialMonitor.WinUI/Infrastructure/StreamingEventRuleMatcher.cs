using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Owned by the detector worker. Keep only keyword.Length - 1 characters per
// literal Terminal rule, so retained text alone cannot repeat a match. Regex
// uses a separate bounded buffer and evaluates only completed logical lines.
// HEX keeps pattern.Length - 1 bytes across fragments of the same RX group.
internal sealed class StreamingEventRuleMatcher
{
    private readonly Dictionary<LogRuleMatcher.CompiledEventRule, string> _tails = new();
    private readonly Dictionary<LogRuleMatcher.CompiledEventRule, byte[]> _hexTails = new();
    internal int RetainedByteCount => _hexTails.Values.Sum(tail => tail.Length);
    private readonly RegexLineBuffer _regexBuffer = new();
    private string? _regexLine;
    private object? _rules;
    private LogRuleMatchMode _activeMode;
    private LogRuleMatchMode _contentMode;
    private long? _lastRxSequence;
    private bool _previousRxPartial;
    private bool _afterBoundary;

    public void Reset()
    {
        _tails.Clear();
        _hexTails.Clear();
        _regexBuffer.Reset();
        _regexLine = null;
        _rules = null;
        _lastRxSequence = null;
        _previousRxPartial = false;
        _afterBoundary = false;
    }

    public void BeginLine(LogLine line, object rules, LogRuleMatchMode activeMode)
    {
        if (line.IsRxStreamBoundary) { Reset(); _afterBoundary = true; return; }
        if (!ReferenceEquals(_rules, rules) || _activeMode != activeMode)
        {
            _tails.Clear();
            _hexTails.Clear();
            _regexBuffer.Reset();
            if (_previousRxPartial) _regexBuffer.Invalidate();
        }
        _rules = rules;
        _activeMode = activeMode;
        _regexLine = line.Direction == LogDirection.Tx ? line.Text : null;
        if (line.Direction != LogDirection.Rx) return;

        var sequenceGap = _lastRxSequence is { } previous && line.SequenceNumber is { } current && current != previous + 1;
        if (_contentMode != line.ContentMode || sequenceGap)
        {
            _tails.Clear();
            _hexTails.Clear();
            _regexBuffer.Reset();
            if (_previousRxPartial || sequenceGap) _regexBuffer.Invalidate();
        }
        if (line.IsPartialRxTerminator) { _tails.Clear(); _hexTails.Clear(); }
        if (_afterBoundary) { _regexBuffer.Invalidate(); _afterBoundary = false; }
        var hasRegex = rules is LogRuleMatcher.CompiledEventRule single ? single.Rule.UseRegex
            : rules is LogRuleMatcher.CompiledEventRule[] array && array.Any(r => r.Rule.UseRegex);
        if (hasRegex && activeMode == LogRuleMatchMode.Terminal) _regexLine = _regexBuffer.Append(line);
        _contentMode = line.ContentMode;
        _lastRxSequence = line.SequenceNumber;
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
            matchedLine = StreamingHighlightRuleMatcher.WithCompletedText(line, _regexLine);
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

        _tails.TryGetValue(rule, out var tail);
        var text = string.Concat(tail, line.Text);
        if (!string.IsNullOrEmpty(tail))
            matchedLine = new LogLine(line.Timestamp, line.Direction, text,
                sequenceNumber: line.SequenceNumber, isPartialRxSegment: line.IsPartialRxSegment,
                contentMode: LogRuleMatchMode.Terminal);

        var retainedLength = Math.Min(source.Keyword.Length - 1, text.Length);
        if (line.IsPartialRxSegment && retainedLength > 0)
            _tails[rule] = text[^retainedLength..];
        else
            _tails.Remove(rule);

        return LogRuleMatcher.IsMatch(matchedLine, rule, activeMode, out error);
    }

    private bool MatchHex(LogLine line, LogRuleMatcher.CompiledEventRule rule,
        List<(DateTimeOffset Timestamp, int Count)>? samples, out LogLine matchedLine)
    {
        var rx = line.Direction == LogDirection.Rx;
        byte[]? prefix = null;
        if (rx) _hexTails.TryGetValue(rule, out prefix);
        var bytes = line.RawBytes.AsSpan();
        var pattern = rule.HexPattern!;
        var fromPrefix = HexRuleTail.MatchedPrefixLength(prefix, bytes, pattern);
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
            if (line.IsPartialRxSegment && limit > 0)
                _hexTails[rule] = HexRuleTail.Keep(prefix, bytes, limit);
            else _hexTails.Remove(rule);
        }
        matchedLine = fromPrefix > 0 ? HexRuleTail.WithPrefix(line, prefix) : line;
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

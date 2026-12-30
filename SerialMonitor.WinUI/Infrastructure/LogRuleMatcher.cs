using System.Globalization;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

public static class LogRuleMatcher
{
    // Receipt-time visibility survives eviction of an earlier matching fragment,
    // but is reusable only for the same filter conditions (not just its name).
    internal static bool SameFilterConditions(CompiledHighlightRule[]? before, CompiledHighlightRule[] after)
    {
        if (ReferenceEquals(before, after)) return true;
        if (before is null || before.Length != after.Length) return false;
        for (var i = 0; i < before.Length; i++)
        {
            var a = before[i]; var b = after[i];
            if (a.Rule.Enabled != b.Rule.Enabled || a.Rule.Mode != b.Rule.Mode || a.Rule.UseRegex != b.Rule.UseRegex ||
                a.Rule.MatchDirection != b.Rule.MatchDirection || a.Rule.CaseSensitive != b.Rule.CaseSensitive) return false;
            if (a.IsHexRule && b.IsHexRule)
            {
                if (!a.HexPattern!.AsSpan().SequenceEqual(b.HexPattern)) return false;
            }
            else if (a.Rule.Keyword != b.Rule.Keyword) return false;
        }
        return true;
    }

    public sealed class CompiledHighlightRule
    {
        internal CompiledHighlightRule(
            HighlightRule rule,
            byte[]? hexPattern,
            string? compileError,
            StringComparison textComparison, RuleRegex? regex = null)
        {
            Rule = rule;
            HexPattern = hexPattern;
            CompileError = compileError;
            TextComparison = textComparison;
            Regex = regex;
        }

        public HighlightRule Rule { get; }

        public bool IsTerminalRule => Rule.Mode == LogRuleMatchMode.Terminal;

        public bool IsHexRule => Rule.Mode == LogRuleMatchMode.Hex && CompileError is null;

        public bool IsInvalid => CompileError is not null;

        internal RuleRegex? Regex { get; }

        internal byte[]? HexPattern { get; }

        internal string? CompileError { get; }

        internal StringComparison TextComparison { get; }
    }

    public sealed class CompiledEventRule
    {
        internal CompiledEventRule(
            EventRule rule,
            byte[]? hexPattern,
            string? compileError,
            StringComparison textComparison, RuleRegex? regex = null)
        {
            Rule = rule;
            HexPattern = hexPattern;
            CompileError = compileError;
            TextComparison = textComparison;
            Regex = regex;
        }

        public EventRule Rule { get; }

        public bool IsTerminalRule => Rule.Mode == LogRuleMatchMode.Terminal;

        public bool IsHexRule => Rule.Mode == LogRuleMatchMode.Hex && CompileError is null;

        public bool IsInvalid => CompileError is not null;

        internal RuleRegex? Regex { get; }

        internal byte[]? HexPattern { get; }

        internal string? CompileError { get; }

        internal StringComparison TextComparison { get; }
    }

    public static CompiledHighlightRule Compile(HighlightRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var snapshot = CloneHighlightRule(rule);
        var comparison = snapshot.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        if (snapshot.UseRegex)
        {
            RuleRegex? regex = null;
            string? error = "Regex is available only in Terminal mode.";
            if (snapshot.Mode == LogRuleMatchMode.Terminal)
                RuleRegex.TryCreate(snapshot.Keyword, snapshot.CaseSensitive, out regex, out error);
            return new CompiledHighlightRule(snapshot, null, error, comparison, regex);
        }

        if (snapshot.Mode != LogRuleMatchMode.Hex)
        {
            return new CompiledHighlightRule(snapshot, null, null, comparison);
        }

        if (!TryParseHexPattern(snapshot.Keyword, out var pattern, out var parseError))
        {
            return new CompiledHighlightRule(
                snapshot,
                null,
                $"Invalid HEX rule pattern: {FormatRuleName(snapshot.Name, snapshot.Keyword)} ({parseError})",
                comparison);
        }

        return new CompiledHighlightRule(snapshot, pattern, null, comparison);
    }

    public static CompiledEventRule Compile(EventRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var snapshot = CloneEventRule(rule);
        var comparison = snapshot.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        if (snapshot.UseRegex)
        {
            RuleRegex? regex = null;
            string? error = "Regex is available only in Terminal mode.";
            if (snapshot.Mode == LogRuleMatchMode.Terminal)
                RuleRegex.TryCreate(snapshot.Keyword, snapshot.CaseSensitive, out regex, out error);
            return new CompiledEventRule(snapshot, null, error, comparison, regex);
        }

        if (snapshot.Mode != LogRuleMatchMode.Hex)
        {
            return new CompiledEventRule(snapshot, null, null, comparison);
        }

        if (!TryParseHexPattern(snapshot.Keyword, out var pattern, out var parseError))
        {
            return new CompiledEventRule(
                snapshot,
                null,
                $"Invalid HEX rule pattern: {FormatRuleName(snapshot.Name, snapshot.Keyword)} ({parseError})",
                comparison);
        }

        return new CompiledEventRule(snapshot, pattern, null, comparison);
    }

    public static bool IsMatch(
        LogLine line,
        HighlightRule rule,
        LogRuleMatchMode activeMode,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(rule);

        error = null;
        if (!rule.Enabled ||
            string.IsNullOrWhiteSpace(rule.Keyword) ||
            activeMode != rule.Mode ||
            !IsDirectionMatch(line, rule.MatchDirection))
        {
            return false;
        }

        return IsMatch(line, Compile(rule), activeMode, out error);
    }

    public static bool IsMatch(
        LogLine line,
        CompiledHighlightRule rule,
        LogRuleMatchMode activeMode,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(rule);

        var source = rule.Rule;
        return IsCompiledMatch(
            line,
            source.Enabled,
            source.Keyword,
            source.Mode,
            IsDirectionMatch(line, source.MatchDirection),
            rule.HexPattern,
            rule.CompileError,
            rule.TextComparison,
            rule.Regex,
            activeMode,
            out error);
    }

    public static bool IsMatch(
        LogLine line,
        EventRule rule,
        LogRuleMatchMode activeMode,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(rule);

        error = null;
        if (!rule.Enabled ||
            string.IsNullOrWhiteSpace(rule.Keyword) ||
            activeMode != rule.Mode ||
            !IsDirectionMatch(line, rule.MatchDirection))
        {
            return false;
        }

        return IsMatch(line, Compile(rule), activeMode, out error);
    }

    public static bool IsMatch(
        LogLine line,
        CompiledEventRule rule,
        LogRuleMatchMode activeMode,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(rule);

        var source = rule.Rule;
        return IsCompiledMatch(
            line,
            source.Enabled,
            source.Keyword,
            source.Mode,
            IsDirectionMatch(line, source.MatchDirection),
            rule.HexPattern,
            rule.CompileError,
            rule.TextComparison,
            rule.Regex,
            activeMode,
            out error);
    }

    public static bool TryParseHexPattern(string? keyword, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(keyword))
        {
            error = "HEX keyword is empty.";
            return false;
        }

        var tokens = keyword
            .Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var result = new List<byte>();
        if (tokens.Length > 1)
        {
            foreach (var rawToken in tokens)
            {
                var token = StripHexPrefix(rawToken);
                if (!TryAppendHexToken(token, result, out error))
                {
                    return false;
                }
            }
        }
        else
        {
            var compact = StripHexPrefix(tokens.Length == 0 ? keyword.Trim() : tokens[0]);
            if (!TryAppendHexToken(compact, result, out error))
            {
                return false;
            }
        }

        bytes = result.ToArray();
        return bytes.Length > 0;
    }

    public static string FormatBytesPreview(byte[]? bytes, int maxBytes = 16)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return "(none)";
        }

        return HexFormatter.Preview(bytes, Math.Max(1, maxBytes));
    }

    private static bool IsCompiledMatch(
        LogLine line,
        bool enabled,
        string keyword,
        LogRuleMatchMode ruleMode,
        bool directionMatches,
        byte[]? hexPattern,
        string? compileError,
        StringComparison textComparison,
        RuleRegex? regex,
        LogRuleMatchMode activeMode,
        out string? error)
    {
        error = null;
        if (!enabled ||
            string.IsNullOrWhiteSpace(keyword) ||
            activeMode != ruleMode ||
            !directionMatches)
        {
            return false;
        }

        if (compileError is not null) { error = compileError; return false; }
        if (regex is not null) return regex.MatchesLine(line, out error);

        return ruleMode == LogRuleMatchMode.Hex
            ? hexPattern is not null && ContainsBytes(line.RawBytes, hexPattern)
            : line.Text.Contains(keyword, textComparison);
    }

    internal static bool IsDirectionMatch(LogLine line, HighlightMatchDirection matchDirection)
    {
        var direction = line.Direction;
        return matchDirection switch
        {
            HighlightMatchDirection.DeviceRx => direction == LogDirection.Rx && !line.IsExternalInput,
            HighlightMatchDirection.ExternalTx => direction == LogDirection.Rx && line.IsExternalInput,
            HighlightMatchDirection.RxOnly => direction == LogDirection.Rx,
            HighlightMatchDirection.TxOnly => direction == LogDirection.Tx,
            _ => direction is LogDirection.Rx or LogDirection.Tx
        };
    }

    internal static bool IsDirectionMatch(LogLine line, EventMatchDirection matchDirection)
    {
        var direction = line.Direction;
        return matchDirection switch
        {
            EventMatchDirection.DeviceRx => direction == LogDirection.Rx && !line.IsExternalInput,
            EventMatchDirection.ExternalTx => direction == LogDirection.Rx && line.IsExternalInput,
            EventMatchDirection.RxOnly => direction == LogDirection.Rx,
            EventMatchDirection.TxOnly => direction == LogDirection.Tx,
            _ => direction is LogDirection.Rx or LogDirection.Tx
        };
    }

    private static bool ContainsBytes(byte[]? source, byte[] pattern)
    {
        if (source is null ||
            pattern.Length == 0 ||
            source.Length < pattern.Length)
        {
            return false;
        }

        for (var start = 0; start <= source.Length - pattern.Length; start++)
        {
            var matched = true;
            for (var offset = 0; offset < pattern.Length; offset++)
            {
                if (source[start + offset] != pattern[offset])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryAppendHexToken(string token, ICollection<byte> bytes, out string error)
    {
        error = string.Empty;
        if (token.Length == 0)
        {
            error = "empty token";
            return false;
        }

        if (token.Length % 2 != 0)
        {
            error = "odd number of hex digits";
            return false;
        }

        for (var index = 0; index < token.Length; index += 2)
        {
            if (!byte.TryParse(token.AsSpan(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                error = "non-hex digit found";
                return false;
            }

            bytes.Add(value);
        }

        return true;
    }

    private static string StripHexPrefix(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? trimmed[2..]
            : trimmed;
    }

    private static string FormatRuleName(string? ruleName, string keyword)
    {
        if (!string.IsNullOrWhiteSpace(ruleName))
        {
            return ruleName.Trim();
        }

        return string.IsNullOrWhiteSpace(keyword)
            ? "(unnamed)"
            : keyword.Trim();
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
            BackgroundColor = rule.BackgroundColor,
            TrayNotificationEnabled = rule.TrayNotificationEnabled,
            SoundNotificationEnabled = rule.SoundNotificationEnabled,
            PopupNotificationEnabled = rule.PopupNotificationEnabled,
            NotificationCooldownSeconds = rule.NotificationCooldownSeconds,
            ShowInEventList = rule.ShowInEventList,
            TriggerSequenceName = rule.TriggerSequenceName
        };
    }
}

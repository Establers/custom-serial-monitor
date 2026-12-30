using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace SerialMonitor.WinUI.Infrastructure;

// A bounded, linear-time regex shared by event, highlight and filter matching.
internal sealed class RuleRegex
{
    internal const int MaxPatternLength = 1024;
    internal const int MaxInputLength = 16_384;
    // Rule clones keep the same immutable keyword across tabs and projections.
    // Weak keys let the engine go with the last copy, even though Regex holds
    // its pattern. A timeout disables only the wrapper that encountered it.
    private static readonly ConditionalWeakTable<string, Compilation> Sensitive = new();
    private static readonly ConditionalWeakTable<string, Compilation> Insensitive = new();
    private sealed record Compilation(Regex? Engine, string? Error);

    internal Regex Engine { get; }
    private string? _runtimeError;

    // EnumerateMatches restarts the engine timeout for each empty result.
    // Bound the aggregate retry work as well, including range highlighting.
    private static bool RetryExpired(ref long started)
    {
        if (started == 0) started = Stopwatch.GetTimestamp();
        return Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(5);
    }

    private string DisableAfterTimeout()
    {
        const string error = "Regex exceeded its time limit; edit or reapply the rule to retry.";
        Interlocked.CompareExchange(ref _runtimeError, error, null);
        return error;
    }

    private RuleRegex(Regex regex) => Engine = regex;

    internal static bool TryCreate(string pattern, bool caseSensitive, out RuleRegex? result, out string? error)
    {
        result = null;
        error = null;
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > MaxPatternLength)
        {
            error = $"Regex must contain 1–{MaxPatternLength} characters.";
            return false;
        }
        var compiled = caseSensitive
            ? Sensitive.GetValue(pattern, static p => Compile(p, true))
            : Insensitive.GetValue(pattern, static p => Compile(p, false));
        error = compiled.Error;
        if (compiled.Engine is null) return false;
        result = new(compiled.Engine);
        return true;
    }

    private static Compilation Compile(string pattern, bool caseSensitive)
    {
        try
        {
            var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
            if (!caseSensitive) options |= RegexOptions.IgnoreCase;
            return new(new Regex(pattern, options, TimeSpan.FromMilliseconds(25)), null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new(null, "Invalid or unsupported regex: " + ex.Message);
        }
    }

    internal bool IsMatch(string text, out string? error)
    {
        error = Volatile.Read(ref _runtimeError);
        if (error is not null || text.Length > MaxInputLength) return false;
        try
        {
            long retries = 0;
            foreach (var match in Engine.EnumerateMatches(text))
            {
                if (match.Length > 0) return true;
                if (RetryExpired(ref retries)) { error = DisableAfterTimeout(); return false; }
            }
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            error = DisableAfterTimeout();
            return false;
        }
    }

    internal bool MatchesLine(Models.LogLine line, out string? error)
    {
        var slot = line.Receipt?.Slot(this) ?? -1;
        if (slot < 0 || line.IsPartialRxSegment || line.IsPartialRxTerminator)
            return IsMatch(line.Text, out error);

        error = Volatile.Read(ref _runtimeError);
        if (error is not null) return false;
        var verdict = (Volatile.Read(ref line.RegexVerdicts) >> slot) & 3;
        if (verdict != 0) return verdict == 2;
        var matched = IsMatch(line.Text, out error);
        if (error is null) Interlocked.Or(ref line.RegexVerdicts, (matched ? 2L : 1L) << slot);
        return matched;
    }

    internal IReadOnlyList<Models.TextMatchRange> Ranges(string text)
    {
        var ranges = new List<Models.TextMatchRange>();
        if (text.Length > MaxInputLength || Volatile.Read(ref _runtimeError) is not null) return ranges;
        try
        {
            long retries = 0;
            foreach (var match in Engine.EnumerateMatches(text))
            {
                if (match.Length > 0) ranges.Add(new(match.Index, match.Length));
                else if (RetryExpired(ref retries)) { DisableAfterTimeout(); ranges.Clear(); break; }
                if (ranges.Count >= 64) break;
            }
        }
        catch (RegexMatchTimeoutException) { DisableAfterTimeout(); ranges.Clear(); }
        return ranges;
    }
}

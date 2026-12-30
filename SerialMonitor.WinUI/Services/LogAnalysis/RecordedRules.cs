using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal sealed class RuleResult(LogRule rule, AnalysisStorage? storage)
{
    internal LogRule Rule { get; } = rule;
    internal MatchedRows Rows { get; } = new(storage);
    internal long Count { get; private set; }
    internal long Checked { get; set; }
    internal long Skipped { get; set; }
    internal string? Error { get; set; }
    private EventStatistics.Accumulator? _stats;
    internal EventStatistics.Row? Statistics => _stats?.ToRow(default);

    internal void Hit(long number, DateTimeOffset at, long segment, int count)
    {
        Count += count;
        Rows.Add(number);
        if (_stats is null) _stats = new(at, segment, count, Rule.Mode, 0);
        else _stats.Add(at, segment, count);
    }
}

// Saved records are complete matching units. There are no notification,
// automation or transmit services here, including for imported trigger rules.
internal sealed class RecordedRules : IDisposable
{
    private readonly StreamingEventRuleMatcher _matcher = new();
    private readonly List<(DateTimeOffset Timestamp, int Count)> _samples = new();
    private readonly LogRuleMatcher.CompiledEventRule[] _compiled;
    private readonly RuleResult[] _highlights;
    internal RuleResult[] Results { get; }
    internal long Events { get; private set; }

    internal RecordedRules(IEnumerable<LogRule> rules, AnalysisStorage? storage = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Results = rules.Where(r => r.Enabled && (r.UseForEvent || r.UseForHighlight || r.UseAsViewFilter))
            .Select(r => new RuleResult(r.Clone(), storage)).ToArray();
        _highlights = Results.Where(r => r.Rule.UseForHighlight).OrderByDescending(r => r.Rule.Priority).ToArray();
        _compiled = Results.Select(result =>
        {
            token.ThrowIfCancellationRequested();
            var r = result.Rule;
            var compiled = LogRuleMatcher.Compile(new EventRule
            {
                Name = r.Name, Keyword = r.Keyword, Mode = r.Mode, UseRegex = r.UseRegex,
                CaseSensitive = r.CaseSensitive, MatchDirection = r.MatchDirection switch
                {
                    HighlightMatchDirection.DeviceRx => EventMatchDirection.DeviceRx,
                    HighlightMatchDirection.ExternalTx => EventMatchDirection.ExternalTx,
                    HighlightMatchDirection.TxOnly => EventMatchDirection.TxOnly,
                    HighlightMatchDirection.RxOnly => EventMatchDirection.RxOnly,
                    _ => EventMatchDirection.Both
                }
            });
            result.Error = compiled.CompileError;
            return compiled;
        }).ToArray();
    }

    internal Func<long, LogRule?> CreateHighlighter(CancellationToken token)
    {
        var readers = _highlights.Where(r => r.Rows.Count != 0)
            .Select(r => (r.Rule, Matches: new MatchedRows.Membership(r.Rows))).ToArray();
        return row =>
        {
            foreach (var r in readers)
            {
                token.ThrowIfCancellationRequested();
                if (r.Matches.Contains(row)) return r.Rule;
            }
            return null;
        };
    }

    internal void Process(SavedRecord record, long segment, CancellationToken token)
    {
        if (!record.IsData || record.Issue != RecordIssue.None || _compiled.Length == 0) return;
        var line = record.Line!;
        // The logger does not retain fragment/terminator flags. In particular
        // never synthesize a regex match by joining adjacent saved records.
        _matcher.BeginLine(line, _compiled, line.ContentMode);
        for (int i = 0; i < _compiled.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var rule = _compiled[i];
            var result = Results[i];
            if (rule.Rule.Mode != line.ContentMode || !LogRuleMatcher.IsDirectionMatch(line, rule.Rule.MatchDirection)) continue;
            if (result.Error != null || rule.Rule.UseRegex && line.Text.Length > RuleRegex.MaxInputLength)
            {
                result.Skipped++;
                continue;
            }
            if (_matcher.IsMatch(line, rule, line.ContentMode, out _, out var error, _samples))
            {
                int count = _samples.Count == 0 ? 1 : _samples[0].Count;
                result.Hit(record.Number, line.Timestamp, segment, count);
                if (result.Rule.UseForEvent) Events += count;
            }
            if (error is null) result.Checked++;
            else { result.Skipped++; result.Error = error; }
        }
    }

    internal void Finish(CancellationToken token)
    {
        _matcher.Reset();
        foreach (var result in Results)
        {
            token.ThrowIfCancellationRequested();
            result.Rows.Finish();
        }
    }

    public void Dispose()
    {
        foreach (var result in Results) result.Rows.Dispose();
    }
}

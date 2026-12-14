using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// The detector writes one sample per match. UI refresh and reset take the same
// short lock; neither formatting nor sorting runs under it. No log lines are kept.
public sealed class EventStatistics
{
    internal const int MaxGroups = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<RuleKey, Accumulator> _groups = new();
    private long _revision;
    private long _total;
    private long _ungrouped;

    internal long Total => Interlocked.Read(ref _total);

    internal readonly record struct RuleKey(string Name, string Keyword, LogRuleMatchMode Mode,
        EventMatchDirection Direction, bool CaseSensitive, bool Regex);

    internal readonly record struct Row(RuleKey Rule, long Count, DateTimeOffset First, DateTimeOffset Latest,
        TimeSpan? Minimum, TimeSpan? Average, TimeSpan? Maximum);

    internal sealed record Snapshot(long Revision, long Total, long Ungrouped, Row[] Rows);

    internal void Record(EventRule rule, DateTimeOffset timestamp)
    {
        if (!rule.ShowInEventList) return;
        var key = new RuleKey(string.IsNullOrWhiteSpace(rule.Name) ? rule.Keyword : rule.Name,
            rule.Keyword, rule.Mode, rule.MatchDirection, rule.CaseSensitive, rule.UseRegex);
        lock (_gate)
        {
            _revision++;
            _total++;
            if (!_groups.TryGetValue(key, out var group))
            {
                // Rule editing and profile changes can create new identities indefinitely.
                if (_groups.Count >= MaxGroups)
                {
                    _ungrouped++;
                    return;
                }
                _groups.Add(key, new Accumulator(timestamp));
                return;
            }
            group.Add(timestamp);
        }
    }

    internal Snapshot? Read(long previousRevision)
    {
        lock (_gate)
        {
            if (previousRevision == _revision) return null;
            var rows = new Row[_groups.Count];
            var i = 0;
            foreach (var (key, group) in _groups) rows[i++] = group.ToRow(key);
            return new Snapshot(_revision, _total, _ungrouped, rows);
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _groups.Clear();
            _total = _ungrouped = 0;
            _revision++;
        }
    }

    private sealed class Accumulator(DateTimeOffset first)
    {
        private long _count = 1;
        private DateTimeOffset _first = first;
        private DateTimeOffset _latest = first;
        private long _intervals;
        private TimeSpan _min = TimeSpan.MaxValue;
        private TimeSpan _max;
        private double _meanTicks;

        public void Add(DateTimeOffset timestamp)
        {
            _count++;
            if (timestamp < _first) _first = timestamp;
            // A late line or a clock correction cannot supply a valid interval.
            if (timestamp < _latest) return;
            var interval = timestamp - _latest;
            _latest = timestamp;
            if (interval < _min) _min = interval;
            if (interval > _max) _max = interval;
            _meanTicks += (interval.Ticks - _meanTicks) / ++_intervals;
        }

        public Row ToRow(RuleKey rule) => new(rule, _count, _first, _latest,
            _intervals == 0 ? null : _min,
            _intervals == 0 ? null : TimeSpan.FromTicks((long)Math.Round(_meanTicks)),
            _intervals == 0 ? null : _max);
    }
}

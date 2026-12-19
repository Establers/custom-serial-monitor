using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// Each sample has one observed timestamp and can count multiple matches.
// UI refresh and reset take the same short lock. Formatting and sorting run
// outside the lock. No log lines are kept.
public sealed class EventStatistics
{
    internal const int MaxGroups = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<RuleKey, Accumulator> _groups = new();
    private long _revision;
    private long _total;
    private long _ungrouped;
    private long _resetGeneration;
    private long _segment;
    private string _port = string.Empty;
    private DateTimeOffset? _startedAt;
    private long _autoReconnects;

    internal long Total => Interlocked.Read(ref _total);
    internal long ResetGeneration => Volatile.Read(ref _resetGeneration);

    internal readonly record struct RuleKey(string Port, string Name, string Keyword, LogRuleMatchMode Mode,
        EventMatchDirection Direction, bool CaseSensitive, bool Regex);

    internal readonly record struct Row(RuleKey Rule, long Count, DateTimeOffset First, DateTimeOffset Latest,
        TimeSpan? Minimum, TimeSpan? Average, TimeSpan? Maximum);

    internal sealed record Snapshot(long Revision, long Total, long Ungrouped, Row[] Rows,
        string Port, DateTimeOffset? StartedAt, long AutoReconnects);

    // Called before the log observer starts. A manual port switch drains the previous
    // detector first. Automatic reconnect keeps the same port and queues its boundary.
    internal void ConnectionOpened(string portName, bool autoReconnect = false)
    {
        lock (_gate)
        {
            _port = portName.Trim().ToUpperInvariant();
            _startedAt ??= DateTimeOffset.Now;
            if (autoReconnect) _autoReconnects++;
            _revision++;
        }
    }

    internal void BreakIntervals()
    {
        lock (_gate) _segment++;
    }

    internal void Record(EventRule rule, DateTimeOffset timestamp, long generation, int count = 1)
    {
        if (!rule.ShowInEventList) return;
        lock (_gate)
        {
            // Do not repopulate a cleared table with lines waiting in the detector.
            if (generation != _resetGeneration) return;
            var key = new RuleKey(_port, string.IsNullOrWhiteSpace(rule.Name) ? rule.Keyword : rule.Name,
                rule.Keyword, rule.Mode, rule.MatchDirection, rule.CaseSensitive, rule.UseRegex);
            _revision++;
            _total += count;
            if (!_groups.TryGetValue(key, out var group))
            {
                // Rule editing and profile changes can create new identities indefinitely.
                if (_groups.Count >= MaxGroups)
                {
                    _ungrouped += count;
                    return;
                }
                _groups.Add(key, new Accumulator(timestamp, _segment, count, rule.Mode));
                return;
            }
            group.Add(timestamp, _segment, count);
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
            return new Snapshot(_revision, _total, _ungrouped, rows, _port, _startedAt, _autoReconnects);
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _groups.Clear();
            _total = _ungrouped = _autoReconnects = 0;
            _startedAt = DateTimeOffset.Now;
            Interlocked.Increment(ref _resetGeneration);
            _revision++;
        }
    }

    private sealed class Accumulator(DateTimeOffset first, long segment, int initialCount, LogRuleMatchMode mode)
    {
        private long _count = initialCount;
        private DateTimeOffset _first = first;
        private DateTimeOffset _latest = first;
        private DateTimeOffset _previous = first;
        private long _segment = segment;
        private long _intervals;
        private TimeSpan _min = TimeSpan.MaxValue;
        private TimeSpan _max;
        private double _meanTicks;

        public void Add(DateTimeOffset timestamp, long segment, int count)
        {
            _count += count;
            if (timestamp < _first) _first = timestamp;
            if (timestamp > _latest) _latest = timestamp;
            if (segment != _segment)
            {
                _segment = segment;
                _previous = timestamp;
                return;
            }
            // One HEX read can span multiple parser records with the same
            // timestamp. Those matches supply no additional timing information.
            if (timestamp < _previous || (mode == LogRuleMatchMode.Hex && timestamp == _previous)) return;
            var interval = timestamp - _previous;
            _previous = timestamp;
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

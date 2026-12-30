using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// Each sample has one observed timestamp and can count multiple matches.
// UI refresh and reset take the same short lock. Formatting and sorting run
// outside the lock. No log lines are kept.
public sealed class EventStatistics
{
    internal const int MaxGroups = 1024;
    internal const int MaxRecentSamples = 65_536;
    // Bounded numeric samples, never log messages or references to RX buffers.
    // Group indexes are stable until Reset. -1 denotes overflow.
    private readonly record struct Sample(DateTimeOffset Time, long Segment, int Group, int Count, long Epoch);
    private readonly Queue<Sample> _recent = new();
    private DateTimeOffset? _discardedThrough;
    private readonly object _gate = new();
    private readonly Dictionary<RuleKey, Accumulator> _groups = new();
    private long _revision;
    private long _total;
    private long _ungrouped;
    private long _resetGeneration;
    private long _resetFloor;
    private DateTimeOffset? _sessionStart;
    private DateTimeOffset? _sessionDiscarded;
    private long _sessionTotal, _sessionUngrouped;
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
        string Port, DateTimeOffset? StartedAt, long AutoReconnects, long Generation = 0, bool HistoryTruncated = false);

    // Called before the log observer starts. A manual port switch drains the previous
    // detector first. Automatic reconnect keeps the same port and queues its boundary.
    internal void ConnectionOpened(string portName, bool autoReconnect = false)
    {
        lock (_gate)
        {
            _port = portName.Trim().ToUpperInvariant();
            _sessionStart = DateTimeOffset.Now;
            _startedAt ??= _sessionStart;
            // Detector inputs already carry the admission epoch. Late arrivals
            // from before reconnect still count locally but never in the share.
            Interlocked.Increment(ref _resetGeneration);
            _sessionTotal = _sessionUngrouped = 0;
            _sessionDiscarded = null;
            foreach (var group in _groups.Values) group.Session = null;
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
            if (generation < _resetFloor || generation > _resetGeneration) return;
            var current = generation == _resetGeneration;
            if (current) _sessionTotal += count;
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
                    if (current) _sessionUngrouped += count;
                    Remember(timestamp, -1, count, generation);
                    return;
                }
                group = new Accumulator(timestamp, _segment, count, rule.Mode, _groups.Count);
                _groups.Add(key, group);
            }
            else group.Add(timestamp, _segment, count);
            if (current)
            {
                if (group.Session is { } session) session.Add(timestamp, _segment, count);
                else group.Session = new(timestamp, _segment, count, rule.Mode, group.Index);
            }
            Remember(timestamp, group.Index, count, generation);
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
            return new Snapshot(_revision, _total, _ungrouped, rows, _port, _startedAt, _autoReconnects, _resetGeneration);
        }
    }

    internal Snapshot ReadSession()
    {
        lock (_gate)
        {
            var rows = new List<Row>(_groups.Count);
            foreach (var (key, group) in _groups)
                if (group.Session is { } session) rows.Add(session.ToRow(key));
            return new Snapshot(_revision, _sessionTotal, _sessionUngrouped, rows.ToArray(), _port, _sessionStart, 0, _resetGeneration);
        }
    }

    private void Remember(DateTimeOffset timestamp, int index, int count, long epoch)
    {
        if (_recent.Count == MaxRecentSamples)
        {
            var removed = _recent.Dequeue();
            if (!_discardedThrough.HasValue || removed.Time > _discardedThrough) _discardedThrough = removed.Time;
            if (removed.Epoch == _resetGeneration && (!_sessionDiscarded.HasValue || removed.Time > _sessionDiscarded))
                _sessionDiscarded = removed.Time;
        }
        _recent.Enqueue(new(timestamp, _segment, index, count, epoch));
    }

    // Copy under the detector lock, then reconstruct intervals off the hot path.
    // A window cannot inherit an interval from a hit outside the requested time range.
    internal Snapshot ReadWindow(DateTimeOffset from, DateTimeOffset through, CancellationToken token, bool sessionOnly = false)
    {
        Sample[] samples;
        RuleKey[] keys;
        Snapshot snapshot;
        lock (_gate)
        {
            samples = _recent.ToArray();
            keys = new RuleKey[_groups.Count];
            foreach (var (key, accumulator) in _groups) keys[accumulator.Index] = key;
            snapshot = new(_revision, 0, 0, [], _port, sessionOnly ? _sessionStart : _startedAt,
                sessionOnly ? 0 : _autoReconnects, _resetGeneration,
                (sessionOnly ? _sessionDiscarded : _discardedThrough) >= from);
        }
        var groups = new Accumulator?[keys.Length];
        long total = 0, ungrouped = 0;
        foreach (var sample in samples)
        {
            token.ThrowIfCancellationRequested();
            if (sessionOnly && sample.Epoch != snapshot.Generation) continue;
            if (sample.Time < from || sample.Time > through) continue;
            total += sample.Count;
            if (sample.Group < 0) { ungrouped += sample.Count; continue; }
            if (groups[sample.Group] is { } group) group.Add(sample.Time, sample.Segment, sample.Count);
            else groups[sample.Group] = new(sample.Time, sample.Segment, sample.Count, keys[sample.Group].Mode, sample.Group);
        }
        var rows = groups.OfType<Accumulator>().Select(group => group.ToRow(keys[group.Index])).ToArray();
        return snapshot with { Rows = rows, Total = total, Ungrouped = ungrouped };
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _groups.Clear();
            _recent.Clear();
            _discardedThrough = null;
            _total = _ungrouped = _autoReconnects = 0;
            _sessionTotal = _sessionUngrouped = 0;
            _sessionDiscarded = null;
            _sessionStart = _startedAt = DateTimeOffset.Now;
            _resetFloor = Interlocked.Increment(ref _resetGeneration);
            _revision++;
        }
    }

    internal sealed class Accumulator(DateTimeOffset first, long segment, int initialCount, LogRuleMatchMode mode, int index)
    {
        public int Index { get; } = index;
        public Accumulator? Session { get; set; }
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

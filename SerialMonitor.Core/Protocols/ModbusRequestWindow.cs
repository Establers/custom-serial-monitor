using System.Runtime.InteropServices;

namespace SerialMonitor.Core.Protocols;

// Single-owner scratch space for one visible monitor. Recompute from the
// bounded capture each time, without holding on to packet data or UI rows.
public sealed class ModbusRequestWindow
{
    private readonly Dictionary<ModbusRequestKey, ModbusRequestActivity.Totals> _groups = new();
    private readonly List<ModbusRequestActivity> _rows = new();
    private static readonly IComparer<ModbusRequestActivity> ByKey =
        Comparer<ModbusRequestActivity>.Create(static (a, b) => a.Key.CompareTo(b.Key));

    // The list is valid until the next refresh. Published activities themselves
    // are stable and may be retained by the caller.
    public IReadOnlyList<ModbusRequestActivity> Refresh(IReadOnlyList<IProtocolFrame> frames, DateTimeOffset asOf)
    {
        _groups.Clear();
        foreach (var (key, frame) in ModbusRequestActivity.Exchanges(frames, asOf, null))
        {
            // Typical polling uses only a few ranges. Reserve for a full scan
            // only once high cardinality is evident, before taking the ref.
            if (_groups.Count == 256 && _groups.Capacity < frames.Count)
                _groups.EnsureCapacity(frames.Count);
            ref var totals = ref CollectionsMarshal.GetValueRefOrAddDefault(_groups, key, out _);
            totals.Add(frame);
        }

        // Preserve the sorted prefix and reuse unchanged snapshots. Only genuinely
        // new keys need inserting, even when the oldest entries have expired.
        int kept = 0;
        for (int i = 0; i < _rows.Count; i++)
        {
            var old = _rows[i];
            if (!_groups.Remove(old.Key, out var totals)) continue;
            _rows[kept++] = old.Values == totals ? old : new ModbusRequestActivity(old.Key, totals);
        }
        _rows.RemoveRange(kept, _rows.Count - kept);
        if (_groups.Count == 0) return _rows;

        _rows.EnsureCapacity(kept + _groups.Count);
        bool batch = _groups.Count > 16;
        foreach (var (key, totals) in _groups)
        {
            var row = new ModbusRequestActivity(key, totals);
            if (batch) _rows.Add(row);
            else _rows.Insert(~_rows.BinarySearch(row, ByKey), row);
        }
        if (batch) _rows.Sort(ByKey);
        return _rows;
    }
}

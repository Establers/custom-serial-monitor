using System.Buffers.Binary;

namespace SerialMonitor.Core.Protocols;

// Addresses are zero based. FC17 (hex) has two independent ranges.
public readonly record struct ModbusRequestKey(byte Unit, byte Function, int Address, int Quantity,
    int WriteAddress = 0, int WriteQuantity = 0) : IComparable<ModbusRequestKey>
{
    public bool HasDistinctReply => Function is not (5 or 6 or 22);

    public int CompareTo(ModbusRequestKey other) =>
        (Unit, Function, Address, Quantity, WriteAddress, WriteQuantity).CompareTo(
            (other.Unit, other.Function, other.Address, other.Quantity, other.WriteAddress, other.WriteQuantity));

    internal static ModbusRequestKey? From(ModbusRtuFrame frame)
    {
        if (frame is not { Kind: ModbusFrameKind.Request, PossibleReadEcho: false,
            UnitId: byte unit, FunctionCode: byte fc } || unit is < 1 or > 247) return null;
        var bytes = frame.Bytes.Span;
        if (fc is 5 or 6 or 22)
        {
            // On a passive tap both directions have the same shape. Only PC TX is certain.
            if (frame.Direction != ProtocolDirection.Tx || bytes.Length != (fc == 22 ? 10 : 8) ||
                fc == 5 && BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]) is not (0 or 0xff00)) return null;
            return new(unit, fc, BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]), 1);
        }
        if (fc is not (>= 1 and <= 4 or 15 or 16 or 23) ||
            !ModbusRequestCorrelation.TryRange(bytes, fc, out int address, out int quantity)) return null;
        return fc == 23
            ? new(unit, fc, address, quantity, BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]),
                BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]))
            : new(unit, fc, address, quantity);
    }
}

// One bounded pass over the analyzer's retained snapshot, in completion (ID) order.
// Nothing is accumulated on the RX path or across capture discontinuities.
public sealed class ModbusRequestActivity
{
    private double _minimumInterval = double.MaxValue, _maximumInterval, _delaySum;
    private DateTimeOffset _first;
    private ModbusRequestActivity(ModbusRequestKey key) => Key = key;

    public ModbusRequestKey Key { get; }
    public int Count { get; private set; }
    public int Exceptions { get; private set; }
    public int TimedReplies { get; private set; }
    public DateTimeOffset LastRequest { get; private set; }
    public DateTimeOffset? LastReply { get; private set; }
    public double? AverageMs => TimedReplies == 0 ? null : _delaySum / TimedReplies;
    public bool HasInterval => Count >= 3 && _minimumInterval > 0;
    public double? PeriodMs
    {
        get
        {
            if (!HasInterval) return null;
            var mean = (LastRequest - _first).TotalMilliseconds / (Count - 1);
            var tolerance = Math.Max(2, mean * .2);
            return _maximumInterval - mean <= tolerance && mean - _minimumInterval <= tolerance ? mean : null;
        }
    }

    private void Add(ModbusRtuFrame frame)
    {
        if (frame.Kind == ModbusFrameKind.Request)
        {
            if (Count++ == 0) _first = frame.Timestamp;
            else
            {
                var interval = (frame.Timestamp - LastRequest).TotalMilliseconds;
                _minimumInterval = Math.Min(_minimumInterval, interval);
                _maximumInterval = Math.Max(_maximumInterval, interval);
            }
            if (frame.Timestamp > LastRequest) LastRequest = frame.Timestamp;
            return;
        }
        if (LastReply is null || frame.Timestamp > LastReply) LastReply = frame.Timestamp;
        if (frame.Kind == ModbusFrameKind.Exception) Exceptions++;
        else if (frame.ResponseMatch is { SharedReceive: false, ObservedDelay: { Ticks: > 0 } delay })
        {
            TimedReplies++;
            _delaySum += delay.TotalMilliseconds;
        }
    }

    public static ModbusRequestActivity[] Summarize(IReadOnlyList<IProtocolFrame> frames, DateTimeOffset asOf)
    {
        var groups = new Dictionary<ModbusRequestKey, ModbusRequestActivity>();
        foreach (var (key, frame) in Exchanges(frames, asOf, null))
        {
            if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new(key));
            group.Add(frame);
        }
        var rows = groups.Values.ToArray();
        Array.Sort(rows, static (a, b) => a.Key.CompareTo(b.Key));
        return rows;
    }

    public static IEnumerable<ModbusRtuFrame> SelectPackets(IReadOnlyList<IProtocolFrame> frames,
        DateTimeOffset asOf, ModbusRequestKey filter) => Exchanges(frames, asOf, filter).Select(x => x.Frame);

    private static IEnumerable<(ModbusRequestKey Key, ModbusRtuFrame Frame)> Exchanges(
        IReadOnlyList<IProtocolFrame> frames, DateTimeOffset asOf, ModbusRequestKey? filter)
    {
        if (frames.Count == 0 || frames[^1] is not ModbusRtuFrame latest) yield break;
        var pending = new Dictionary<long, ModbusRequestKey>();
        var start = asOf.AddMinutes(-1);
        foreach (var raw in frames)
        {
            if (raw is not ModbusRtuFrame { CrcStatus: ModbusCrcStatus.Valid } frame ||
                frame.Session != latest.Session || frame.CaptureSegment != latest.CaptureSegment ||
                frame.Timestamp <= start || frame.Timestamp > asOf) continue;
            if (frame.ResponseMatch is { } match)
            {
                // A three-byte bit payload has the same frame length as a request.
                // Only the analyzer's confirmed match resolves that ambiguity.
                if (frame.Direction == ProtocolDirection.Rx &&
                    frame.Kind is ModbusFrameKind.Response or ModbusFrameKind.RequestOrResponse or ModbusFrameKind.Exception &&
                    pending.Remove(match.RequestId, out var linked) && frame.UnitId == linked.Unit && frame.MatchesCode(linked.Function))
                    yield return (linked, frame);
            }
            else if (ModbusRequestKey.From(frame) is { } key && (filter is null || filter == key))
            {
                if (key.HasDistinctReply) pending[frame.Id] = key;
                yield return (key, frame);
            }
        }
    }
}

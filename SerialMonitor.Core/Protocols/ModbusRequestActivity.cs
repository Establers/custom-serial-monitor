using System.Buffers;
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

// A published row is immutable. The next refresh can reuse it without mutating
// statistics still displayed in a frozen list or held by another consumer.
public sealed class ModbusRequestActivity
{
    internal readonly Totals Values;
    internal ModbusRequestActivity(ModbusRequestKey key, in Totals values) => (Key, Values) = (key, values);

    public ModbusRequestKey Key { get; }
    public int Count => Values.Count;
    public int Exceptions => Values.Exceptions;
    public int TimedReplies => Values.TimedReplies;
    public DateTimeOffset LastRequest => Values.LastRequest;
    public DateTimeOffset? LastReply => Values.LastReply;
    public double? AverageMs => TimedReplies == 0 ? null : Values.DelaySum / TimedReplies;
    public bool HasInterval => Count >= 3 && Values.MinimumInterval > 0;
    public double? PeriodMs
    {
        get
        {
            if (!HasInterval) return null;
            var mean = (LastRequest - Values.First).TotalMilliseconds / (Count - 1);
            var tolerance = Math.Max(2, mean * .2);
            return Values.MaximumInterval - mean <= tolerance && mean - Values.MinimumInterval <= tolerance ? mean : null;
        }
    }

    internal record struct Totals
    {
        internal int Count, Exceptions, TimedReplies;
        internal double MinimumInterval, MaximumInterval, DelaySum;
        internal DateTimeOffset First, LastRequest;
        internal DateTimeOffset? LastReply;

        internal void Add(ModbusRtuFrame frame)
        {
            if (frame.Kind == ModbusFrameKind.Request)
            {
                if (Count++ == 0)
                {
                    First = frame.Timestamp;
                    MinimumInterval = double.MaxValue;
                }
                else
                {
                    var interval = (frame.Timestamp - LastRequest).TotalMilliseconds;
                    MinimumInterval = Math.Min(MinimumInterval, interval);
                    MaximumInterval = Math.Max(MaximumInterval, interval);
                }
                if (frame.Timestamp > LastRequest) LastRequest = frame.Timestamp;
                return;
            }
            if (LastReply is null || frame.Timestamp > LastReply) LastReply = frame.Timestamp;
            if (frame.Kind == ModbusFrameKind.Exception) Exceptions++;
            else if (frame.ResponseMatch is { SharedReceive: false, ObservedDelay: { Ticks: > 0 } delay })
            {
                TimedReplies++;
                DelaySum += delay.TotalMilliseconds;
            }
        }
    }

    public static ModbusRequestActivity[] Summarize(IReadOnlyList<IProtocolFrame> frames, DateTimeOffset asOf) =>
        new ModbusRequestWindow().Refresh(frames, asOf).ToArray();

    public static IEnumerable<ModbusRtuFrame> SelectPackets(IReadOnlyList<IProtocolFrame> frames,
        DateTimeOffset asOf, ModbusRequestKey filter) => Exchanges(frames, asOf, filter).Select(x => x.Frame);

    internal static IEnumerable<(ModbusRequestKey Key, ModbusRtuFrame Frame)> Exchanges(
        IReadOnlyList<IProtocolFrame> frames, DateTimeOffset asOf, ModbusRequestKey? filter)
    {
        if (frames.Count == 0 || frames[^1] is not ModbusRtuFrame latest) yield break;
        var start = asOf.AddMinutes(-1);
        // The analyzer has already paired the frames. Record eligibility by
        // snapshot position, not a second hash table of outstanding requests.
        // Keep only a flag per frame: a cold pool rent for a full capture must
        // stay off the large object heap, even when readers change threads.
        var pending = ArrayPool<bool>.Shared.Rent(frames.Count);
        try
        {
            for (int i = 0; i < frames.Count; i++)
            {
                pending[i] = false;
                if (frames[i] is not ModbusRtuFrame { CrcStatus: ModbusCrcStatus.Valid } frame ||
                    frame.Session != latest.Session || frame.CaptureSegment != latest.CaptureSegment ||
                    frame.Timestamp <= start || frame.Timestamp > asOf) continue;
                if (frame.ResponseMatch is { } match)
                {
                    // A three-byte bit payload can be request length. Only an
                    // analyzer-confirmed match resolves that ambiguity.
                    if (frame.Direction != ProtocolDirection.Rx ||
                        frame.Kind is not (ModbusFrameKind.Response or ModbusFrameKind.RequestOrResponse or ModbusFrameKind.Exception))
                        continue;
                    int index = FindRequest(frames, i, match.RequestId);
                    if (index < 0 || !pending[index]) continue;
                    pending[index] = false;
                    if (frames[index] is ModbusRtuFrame request && ModbusRequestKey.From(request) is { } linked &&
                        frame.UnitId == linked.Unit && frame.MatchesCode(linked.Function))
                        yield return (linked, frame);
                }
                else if (ModbusRequestKey.From(frame) is { } key && (filter is null || filter == key))
                {
                    pending[i] = key.HasDistinctReply;
                    yield return (key, frame);
                }
            }
        }
        finally { ArrayPool<bool>.Shared.Return(pending); }
    }

    private static int FindRequest(IReadOnlyList<IProtocolFrame> frames, int before, long id)
    {
        var offset = id - frames[0].Id;
        if (offset >= 0 && offset < before && frames[(int)offset].Id == id) return (int)offset;
        // A reduced capture can have gaps. IDs still follow completion order.
        int low = 0, high = before - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            long current = frames[mid].Id;
            if (current == id) return mid;
            if (current < id) low = mid + 1;
            else high = mid - 1;
        }
        return -1;
    }
}

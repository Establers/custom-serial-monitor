using System.Buffers.Binary;

namespace SerialMonitor.Core.Protocols;

public readonly record struct ModbusReadMatch(long RequestId, byte Area, int Address, int Quantity);

// The observer sees only captured traffic. Keep at most one candidate per unit
// and function, and discard overlapping candidates rather than choosing a range.
internal sealed class ModbusReadCorrelation
{
    private static readonly TimeSpan MaximumResponseAge = TimeSpan.FromSeconds(2);
    private readonly Dictionary<(byte Unit, byte Function), PendingRead> _pending = new();

    private readonly record struct PendingRead(ModbusReadMatch Match, DateTimeOffset Timestamp,
        ProtocolDirection Direction, long RepliesToDiscard);

    public void Reset() => _pending.Clear();

    public static bool IsRead(byte function) => function is >= 1 and <= 4 or 23;

    public ModbusReadMatch? Observe(ModbusRtuFrame frame, long frameId)
    {
        if (frame.Status is not (ModbusFrameStatus.Decoded or ModbusFrameStatus.Exception))
        {
            Reset();
            return null;
        }

        if (frame.UnitId is not byte unit || unit is < 1 or > 247 || frame.FunctionCode is not byte code)
            return null;
        var function = (byte)(code & 0x7F);
        if (!IsRead(function)) return null;

        var key = (unit, function);
        var hasPending = _pending.TryGetValue(key, out var previous);
        if (hasPending && (frame.Timestamp < previous.Timestamp || frame.Timestamp - previous.Timestamp > MaximumResponseAge))
        {
            _pending.Remove(key);
            hasPending = false;
        }

        var bytes = frame.Bytes.Span;
        if ((frame.Kind is ModbusFrameKind.Request or ModbusFrameKind.RequestOrResponse) &&
            TryReadRange(bytes, function, frameId, out var read))
        {
            // A read request echoed to RX after the same PC TX carries the
            // identical read range. Keep the earlier observation and deadline.
            if (hasPending && previous.RepliesToDiscard == 0 && frame.Kind == ModbusFrameKind.Request && previous.Direction == ProtocolDirection.Tx &&
                frame.Direction == ProtocolDirection.Rx && function != 23 &&
                previous.Match.Address == read.Address && previous.Match.Quantity == read.Quantity)
                return null;
            var repliesToDiscard = hasPending ? Math.Max(1, previous.RepliesToDiscard) + 1
                : frame.Kind == ModbusFrameKind.RequestOrResponse ? 1 : 0;
            _pending[key] = new(read, frame.Timestamp, frame.Direction, repliesToDiscard);
            return null;
        }

        if (frame.Direction != ProtocolDirection.Rx || !hasPending || frame.Kind == ModbusFrameKind.Request) return null;
        // An overlapping read may still reply after the first reply or exception.
        // Keep the ambiguity until all possible replies have been observed or expired.
        if (previous.RepliesToDiscard > 1)
        {
            _pending[key] = previous with { RepliesToDiscard = previous.RepliesToDiscard - 1 };
            return null;
        }
        _pending.Remove(key);
        return previous.RepliesToDiscard == 0 && frame.Kind != ModbusFrameKind.Exception &&
            MatchesResponse(bytes, function, previous.Match.Quantity) ? previous.Match : null;
    }

    private static bool TryReadRange(ReadOnlySpan<byte> bytes, byte function, long requestId, out ModbusReadMatch read)
    {
        read = default;
        if (function == 23)
        {
            if (bytes.Length < 15) return false;
            var writeAddress = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]);
            var writeQuantity = BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]);
            if (writeQuantity is < 1 or > 121 || writeAddress + writeQuantity > 65536 ||
                bytes[10] != writeQuantity * 2 || bytes.Length != 13 + bytes[10]) return false;
        }
        else if (bytes.Length != 8) return false;
        var address = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        var quantity = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
        if (quantity == 0 || quantity > (function <= 2 ? 2000 : 125) || address + quantity > 65536) return false;
        read = new(requestId, function == 23 ? (byte)3 : function, address, quantity);
        return true;
    }

    private static bool MatchesResponse(ReadOnlySpan<byte> bytes, byte function, int quantity)
    {
        var byteCount = function <= 2 ? (quantity + 7) / 8 : quantity * 2;
        if (bytes.Length != byteCount + 5 || bytes[2] != byteCount) return false;
        var usedBits = quantity % 8;
        return function > 2 || usedBits == 0 || (bytes[3 + byteCount - 1] >> usedBits) == 0;
    }
}

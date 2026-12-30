using System.Buffers.Binary;

namespace SerialMonitor.Core.Protocols;

public readonly record struct ModbusReadMatch(long RequestId, byte Area, int Address, int Quantity);

// The observer sees only captured traffic. Keep at most one candidate per unit
// and function, and discard overlapping candidates rather than choosing a range.
internal sealed class ModbusRequestCorrelation
{
    private static readonly TimeSpan MaximumResponseAge = TimeSpan.FromSeconds(2);
    private readonly Dictionary<(byte Unit, byte Function), Pending> _pending = new();

    private readonly record struct Pending(long Id, int Address, int Quantity, DateTimeOffset Timestamp,
        ModbusRtuFramer.Observation End, ProtocolDirection Direction, long RepliesToDiscard);

    public void Reset() => _pending.Clear();

    public (ModbusResponseMatch? Response, ModbusReadMatch? Read, bool PossibleEcho) Observe(ModbusRtuFrame frame, long frameId,
        ModbusRtuFramer.Observation first, ModbusRtuFramer.Observation last)
    {
        if (frame.Status is not (ModbusFrameStatus.Decoded or ModbusFrameStatus.Exception))
        {
            Reset();
            return default;
        }

        if (frame.UnitId is not byte unit || unit is < 1 or > 247 || frame.FunctionCode is not byte code)
            return default;
        var function = (byte)(code & 0x7F);
        if (function is not (>= 1 and <= 4 or 15 or 16 or 23)) return default;

        var key = (unit, function);
        var hasPending = _pending.TryGetValue(key, out var previous);
        if (hasPending && (frame.Timestamp < previous.End.Timestamp || frame.Timestamp - previous.Timestamp > MaximumResponseAge))
        {
            _pending.Remove(key);
            hasPending = false;
        }

        var bytes = frame.Bytes.Span;
        if ((frame.Kind is ModbusFrameKind.Request or ModbusFrameKind.RequestOrResponse) &&
            TryRange(bytes, function, out var address, out var quantity))
        {
            // A read request echoed to RX after the same PC TX carries the
            // identical read range. A retry can echo too. Keep the original
            // deadline and any outstanding ambiguity between real requests.
            if (hasPending && frame.Kind == ModbusFrameKind.Request && previous.Direction == ProtocolDirection.Tx &&
                frame.Direction == ProtocolDirection.Rx && function <= 4 &&
                previous.Address == address && previous.Quantity == quantity)
                return (null, null, true);
            var repliesToDiscard = hasPending ? Math.Max(1, previous.RepliesToDiscard) + 1
                : frame.Kind == ModbusFrameKind.RequestOrResponse ? 1 : 0;
            _pending[key] = new(frameId, address, quantity, frame.Timestamp, last, frame.Direction, repliesToDiscard);
            return default;
        }

        if (frame.Direction != ProtocolDirection.Rx || !hasPending || frame.Kind == ModbusFrameKind.Request) return default;
        // An overlapping read may still reply after the first reply or exception.
        // Keep the ambiguity until all possible replies have been observed or expired.
        if (previous.RepliesToDiscard > 1)
        {
            _pending[key] = previous with { RepliesToDiscard = previous.RepliesToDiscard - 1 };
            return default;
        }
        _pending.Remove(key);
        if (previous.RepliesToDiscard != 0) return default;
        var exception = frame.Kind == ModbusFrameKind.Exception;
        if (!exception && !MatchesResponse(bytes, function, previous)) return default;
        var shared = previous.Direction == ProtocolDirection.Rx && previous.End.InputId == first.InputId;
        var elapsed = first.Timestamp - previous.End.Timestamp;
        var response = new ModbusResponseMatch(previous.Id, !shared && elapsed > TimeSpan.Zero ? elapsed : null, shared);
        if (exception || function is 15 or 16) return (response, null, false);
        return (response, new ModbusReadMatch(previous.Id, function == 23 ? (byte)3 : function, previous.Address, previous.Quantity), false);
    }

    internal static bool TryRange(ReadOnlySpan<byte> bytes, byte function, out int address, out int quantity)
    {
        address = quantity = 0;
        if (bytes.Length < 8) return false;
        address = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        quantity = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
        if (quantity == 0 || address + quantity > 65536) return false;
        if (function is 15 or 16)
        {
            var byteCount = function == 15 ? (quantity + 7) / 8 : quantity * 2;
            return quantity <= (function == 15 ? 1968 : 123) && bytes.Length == 9 + byteCount && bytes[6] == byteCount;
        }
        if (function == 23)
        {
            if (bytes.Length < 15) return false;
            var writeAddress = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]);
            var writeQuantity = BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]);
            if (writeQuantity is < 1 or > 121 || writeAddress + writeQuantity > 65536 ||
                bytes[10] != writeQuantity * 2 || bytes.Length != 13 + bytes[10]) return false;
        }
        else if (bytes.Length != 8) return false;
        return quantity <= (function <= 2 ? 2000 : 125);
    }

    private static bool MatchesResponse(ReadOnlySpan<byte> bytes, byte function, Pending request)
    {
        var quantity = request.Quantity;
        if (function is 15 or 16)
            return bytes.Length == 8 && BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]) == request.Address &&
                BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]) == quantity;
        var byteCount = function <= 2 ? (quantity + 7) / 8 : quantity * 2;
        if (bytes.Length != byteCount + 5 || bytes[2] != byteCount) return false;
        var usedBits = quantity % 8;
        return function > 2 || usedBits == 0 || (bytes[3 + byteCount - 1] >> usedBits) == 0;
    }
}

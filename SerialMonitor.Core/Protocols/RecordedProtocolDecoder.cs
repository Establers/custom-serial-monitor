namespace SerialMonitor.Core.Protocols;

public readonly record struct RecordedFrame(IProtocolFrame Packet, long FirstRow, long LastRow, int ByteOffset, bool PossibleEcho);

// One synchronous consumer. Disk speed must never change the framing decisions.
// Source spans cover only bytes still pending in the two bounded framers.
public sealed class RecordedProtocolDecoder(ProtocolKind kind, Action<RecordedFrame> emit)
{
    private readonly Lane _rx = new(kind, ProtocolDirection.Rx);
    private readonly Lane _tx = new(kind, ProtocolDirection.Tx);
    private readonly ModbusRequestCorrelation _requests = new();
    private long _id, _segment = 1;

    public void Feed(long row, ProtocolDirection direction, ReadOnlySpan<byte> bytes, DateTimeOffset at,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FlushIdle(_rx, at);
        FlushIdle(_tx, at);
        var lane = direction == ProtocolDirection.Rx ? _rx : _tx;
        lane.Append(row, bytes.Length, at);
        if (lane.Modbus is { } modbus)
        {
            if (direction == ProtocolDirection.Tx) _rx.Modbus!.EmitAvailable(OnModbus);
            modbus.Feed(bytes, at, OnModbus, token);
            if (direction == ProtocolDirection.Tx) modbus.EmitAvailable(OnModbus);
        }
        else lane.Bacnet!.Feed(bytes, at, OnBacnet, token);
    }

    private void FlushIdle(Lane lane, DateTimeOffset next)
    {
        if (lane.LastAt is { } last && next - last >= TimeSpan.FromMilliseconds(50))
            Flush(lane);
    }

    private void Flush(Lane lane)
    {
        if (lane.Modbus is { } modbus) modbus.Flush(OnModbus);
        else lane.Bacnet!.Flush(OnBacnet);
        lane.LastAt = null;
    }

    public void EndSegment()
    {
        Flush(_rx);
        Flush(_tx);
        _requests.Reset();
        _rx.Reset();
        _tx.Reset();
        _segment++;
    }

    private void OnModbus(ModbusRtuFrame frame)
    {
        var lane = frame.Direction == ProtocolDirection.Rx ? _rx : _tx;
        var framer = lane.Modbus!;
        var (response, read, echo) = _requests.Observe(frame, ++_id, framer.FirstByte, framer.LastByte);
        var packet = frame with { Id = _id, Session = _segment, CaptureSegment = _segment,
            ResponseMatch = response, ReadMatch = read, PossibleReadEcho = echo };
        emit(lane.Locate(packet, echo));
    }

    private void OnBacnet(BacnetMstpFrame frame)
    {
        var lane = frame.Direction == ProtocolDirection.Rx ? _rx : _tx;
        emit(lane.Locate(frame with { Id = ++_id, Session = _segment }, false));
    }

    private sealed class Lane(ProtocolKind protocol, ProtocolDirection direction)
    {
        internal readonly ModbusRtuFramer? Modbus = protocol == ProtocolKind.ModbusRtu ? new(direction) : null;
        internal readonly BacnetMstpFramer? Bacnet = protocol == ProtocolKind.BacnetMstp ? new(direction) : null;
        internal DateTimeOffset? LastAt;
        private readonly Queue<(long Row, long Start, long End)> _spans = new();
        private long _accepted, _consumed;

        internal void Append(long row, int count, DateTimeOffset at)
        {
            if (count == 0) return;
            _spans.Enqueue((row, _accepted, _accepted + count));
            _accepted += count;
            LastAt = at;
        }

        internal RecordedFrame Locate(IProtocolFrame packet, bool echo)
        {
            // BACnet calls emit before consuming the frame, after any leading pad.
            var start = Bacnet?.ConsumedBytes ?? _consumed;
            while (_spans.Peek().End <= start) _spans.Dequeue();
            var first = _spans.Peek();
            _consumed = start + packet.Length;
            while (_spans.Peek().End < _consumed) _spans.Dequeue();
            var last = _spans.Peek();
            if (last.End == _consumed) _spans.Dequeue();
            return new(packet, first.Row, last.Row, checked((int)(start - first.Start)), echo);
        }

        internal void Reset()
        {
            _accepted = _consumed = 0;
            _spans.Clear();
            Modbus?.Reset();
            Bacnet?.Reset();
        }
    }
}

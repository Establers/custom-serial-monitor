using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed record ModbusBitChange(DateTimeOffset Timestamp, int Address, string Name, uint Before, uint After)
{
    public string Label => $"{Timestamp.ToLocalTime():MM-dd HH:mm:ss.fff} · {Address} · {Name} · {Before} → {After}";
}

internal static class ModbusBitHistory
{
    public const int MaximumChanges = 100;

    // Different requests may cover different subsets. Date each transition by its first new sample.
    public static IReadOnlyList<ModbusBitChange> Find(IReadOnlyList<IProtocolFrame> frames, ModbusRtuFrame selected,
        ModbusReadMatch range, ModbusSensorDefinition product, CancellationToken token)
    {
        var points = product.Points.Where(p => p.Area == range.Area && (p.Area <= 2 || p.BitFields is not null) &&
                p.Address >= range.Address && p.Address < range.Address + range.Quantity)
            .Select(p => p.Item()).Where(item => item.Address + item.RegisterCount <= range.Address + range.Quantity)
            .OrderBy(item => item.Address).ToArray();
        if (points.Length == 0) return [];
        // Avoid allocating a UI row for every change in a busy capture.
        var changes = new Queue<(DateTimeOffset Time, int Address, string Name, uint Before, uint After)>(MaximumChanges);
        void Remember(DateTimeOffset time, int address, string name, uint before, uint after)
        {
            if (changes.Count == MaximumChanges) changes.Dequeue();
            changes.Enqueue((time, address, name, before, after));
        }
        var previous = new (ushort First, ushort Second, bool Seen)[points.Length];
        var names = points.Select(p => p.BitFields?.Select(f =>
            $"{p.Name} · b{ModbusObservedValues.RangeText(f.Offset, f.Width)} {f.Name}").ToArray()).ToArray();
        Span<ushort> words = stackalloc ushort[2];
        foreach (var packet in frames)
        {
            token.ThrowIfCancellationRequested();
            if (packet is not ModbusRtuFrame frame || frame.Id > selected.Id ||
                frame.Session != selected.Session || frame.CaptureSegment != selected.CaptureSegment) continue;
            if (frame.UnitId != selected.UnitId || frame.Direction != ProtocolDirection.Rx || frame.Status != ModbusFrameStatus.Decoded ||
                frame.ReadMatch is not { } match || match.Area != range.Area || match.Address >= range.Address + range.Quantity ||
                match.Address + match.Quantity <= range.Address) continue;
            var data = frame.Bytes.Span[3..^2];
            for (var j = 0; j < points.Length; j++)
            {
                var point = points[j];
                var offset = point.Address - match.Address;
                if (offset < 0 || offset + point.RegisterCount > match.Quantity) continue;
                var first = ModbusObservedValues.ReadWord(data, match.Area, offset);
                var second = point.RegisterCount == 2 ? ModbusObservedValues.ReadWord(data, match.Area, offset + 1) : (ushort)0;
                var old = previous[j];
                previous[j] = (first, second, true);
                if (!old.Seen || (first == old.First && second == old.Second)) continue;
                if (point.BitFields is null)
                    Remember(frame.Timestamp, point.Address, point.Name, old.First, first);
                else
                {
                    words[0] = old.First;
                    words[1] = old.Second;
                    var before = ModbusItemCodec.DecodeBits(words, point);
                    words[0] = first;
                    words[1] = second;
                    var after = ModbusItemCodec.DecodeBits(words, point);
                    for (var k = 0; k < point.BitFields.Length; k++)
                    {
                        var field = point.BitFields[k];
                        var oldValue = field.Extract(before);
                        var newValue = field.Extract(after);
                        if (oldValue == newValue) continue;
                        Remember(frame.Timestamp, point.Address, names[j]![k], oldValue, newValue);
                    }
                }
            }
        }
        return changes.Reverse().Select(c => new ModbusBitChange(c.Time, c.Address, c.Name, c.Before, c.After)).ToArray();
    }
}

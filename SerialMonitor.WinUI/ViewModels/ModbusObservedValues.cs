using System.Buffers.Binary;
using Microsoft.UI.Xaml;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed record ModbusObservedValueRow(string Address, string Name, string Value, string Raw, string BitFields = "")
{
    public Visibility BitFieldsVisibility => BitFields.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string Details => $"{Address} · {Name} · {Value}\nHEX {Raw}" + (BitFields.Length == 0 ? "" : "\n" + BitFields);
}

internal static class ModbusObservedValues
{
    public static ModbusObservedValueRow[] Decode(ModbusRtuFrame frame, ModbusReadMatch match, ModbusSensorDefinition definition) =>
        DecodeData(frame.Bytes.Span[3..^2], match, definition);

    internal static ModbusObservedValueRow[] DecodeData(ReadOnlySpan<byte> data, ModbusReadMatch match, ModbusSensorDefinition definition,
        bool completeOnly = false)
    {
        var items = new Dictionary<int, ModbusItemDefinition>();
        var end = match.Address + match.Quantity;
        foreach (var point in definition.Points)
        {
            if (point.Area != match.Area || point.Address >= end || point.Address + 2 <= match.Address) continue;
            var item = point.Item();
            for (var address = Math.Max(match.Address, item.Address); address < Math.Min(end, item.Address + item.RegisterCount); address++)
                items.Add(address, item);
        }

        var rows = new List<ModbusObservedValueRow>();
        Span<ushort> words = stackalloc ushort[2];
        for (var address = match.Address; address < end;)
        {
            var offset = address - match.Address;
            words[0] = ReadWord(data, match.Area, offset);
            if (!items.TryGetValue(address, out var item))
            {
                if (completeOnly) { address++; continue; }
                var raw = RawText(words[..1], match.Area);
                rows.Add(new(address.ToString(), UiText.Get("ModbusObservedUndefined", "Undefined address"),
                    match.Area <= 2 ? raw : $"0x{raw}", raw));
                address++;
                continue;
            }

            var count = Math.Min(end, item.Address + item.RegisterCount) - address;
            if (completeOnly && count != item.RegisterCount) { address += count; continue; }
            if (count == 2) words[1] = ReadWord(data, match.Area, offset + 1);
            var value = UiText.Get("ModbusObservedPartial", "Partial value");
            var bits = "";
            if (count == item.RegisterCount)
            {
                if (item.ValueType == ModbusValueType.Float32 && !double.IsFinite(ModbusItemCodec.Decode(words, item).Value))
                    value = UiText.Get("ModbusObservedNonFinite", "Non-finite value");
                else
                    value = $"{ModbusItemCodec.FormatEngineeringValue(words, item)} {item.Unit}".TrimEnd();
                if (item.BitFields is { } fields) bits = FormatBits(fields, ModbusItemCodec.DecodeBits(words, item));
            }
            rows.Add(new(RangeText(address, count), item.Name, value, RawText(words[..count], match.Area), bits));
            address += count;
        }
        return rows.ToArray();
    }

    public static string RangeText(int address, int count) => count == 1 ? address.ToString() : $"{address}–{address + count - 1}";

    public static string FormatBits(ModbusBitField[] fields, uint? raw = null) =>
        string.Join(" · ", fields.Select(field => $"b{RangeText(field.Offset, field.Width)} {field.Name}" +
            (raw is uint value ? $"={field.Extract(value)}" : "")));

    internal static ushort ReadWord(ReadOnlySpan<byte> data, byte area, int offset) => area <= 2
        ? (ushort)((data[offset / 8] >> (offset % 8)) & 1)
        : BinaryPrimitives.ReadUInt16BigEndian(data[(offset * 2)..]);

    private static string RawText(ReadOnlySpan<ushort> words, byte area) => area <= 2 ? words[0].ToString()
        : words.Length == 1 ? $"{words[0]:X4}" : $"{words[0]:X4} {words[1]:X4}";
}

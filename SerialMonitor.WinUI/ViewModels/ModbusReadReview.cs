using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed record ModbusComparedValue(ModbusObservedValueRow Example, ModbusObservedValueRow Received)
{
    public string Label => $"{Received.Address} · {Received.Name}";
    public string ExampleValue => Format(Example);
    public string ReceivedValue => Format(Received);
    private static string Format(ModbusObservedValueRow row) =>
        $"{row.Value}\nHEX {row.Raw}" + (row.BitFields.Length == 0 ? "" : "\n" + row.BitFields);
}

// The selected response, product and bounded unfiltered display snapshot stay together while the dialog is open.
internal sealed class ModbusReadReview(ModbusRtuFrame selected, ModbusReadMatch match, ModbusSensorDefinition product,
    IReadOnlyList<IProtocolFrame> snapshot)
{
    public string Heading => $"{product.Name} · ID {selected.UnitId} · FC{selected.FunctionCode:00} · " +
        $"{ModbusObservedValues.RangeText(match.Address, match.Quantity)} · {selected.Timestamp.ToLocalTime():HH:mm:ss.fff}";
    public string Source => product.Source;

    public ModbusReadExample? BestExample()
    {
        if (product.ReadExamples is not { } examples) return null;
        var points = product.Points.Where(p => p.Area == match.Area && p.Address >= match.Address)
            .Select(p => (p.Address, End: p.Address + p.Item().RegisterCount))
            .Where(p => p.End <= match.Address + match.Quantity).ToArray();
        ModbusReadExample? best = null;
        var most = 0;
        foreach (var example in examples)
        {
            var (request, _) = example.Decode();
            if (request.Function != match.Area) continue;
            var count = points.Count(p => p.Address >= request.Address && p.End <= request.Address + request.Quantity);
            if (count <= most) continue;
            most = count;
            best = example;
        }
        return best;
    }

    public (ModbusReadRequest Request, ModbusComparedValue[] Rows) Compare(ModbusReadExample example)
    {
        var (request, response) = example.Decode();
        if (request.Function != match.Area)
            throw new ArgumentException($"선택한 응답과 같은 FC{match.Area:00} 읽기 예시를 입력하세요.");
        var range = new ModbusReadMatch(0, request.Function, request.Address, request.Quantity);
        var reference = ModbusObservedValues.DecodeData(response.AsSpan(3, response.Length - 5), range, product, completeOnly: true);
        var actual = ModbusObservedValues.DecodeData(selected.Bytes.Span[3..^2], match, product, completeOnly: true);
        var rows = reference.Join(actual, a => a.Address, b => b.Address, (a, b) => new ModbusComparedValue(a, b)).ToArray();
        if (rows.Length == 0) throw new ArgumentException("두 응답에서 전체 주소가 일치하는 제품 항목이 없어요.");
        return (request, rows);
    }

    public Task<IReadOnlyList<ModbusBitChange>> ChangesAsync(CancellationToken token) =>
        Task.Run(() => ModbusBitHistory.Find(snapshot, selected, match, product, token), token);
}

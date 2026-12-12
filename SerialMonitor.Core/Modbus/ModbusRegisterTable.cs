using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Modbus;

// One table describes one product. The importer never infers a reference-address base.
public static class ModbusRegisterTable
{
    public static ModbusSensorDefinition Read(Stream input, string fileName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length > 2 * 1024 * 1024) throw new InvalidDataException("표 파일은 2 MiB 이하로 선택하세요.");
        var rows = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".xlsx" => ModbusWorksheet.Read(input, token),
            ".csv" => ReadText(input, ",", token),
            ".tsv" => ReadText(input, "\t", token),
            _ => throw new InvalidDataException("XLSX, CSV 또는 TSV 파일을 선택하세요.")
        };
        var definition = new ModbusSensorDefinition { SchemaVersion = 1, Source = Path.GetFileName(fileName) };
        var occupied = new HashSet<(int, int)>();
        Dictionary<string, int>? columns = null;
        foreach (var (number, cells) in rows)
        {
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            try
            {
                if (columns is null)
                {
                    columns = ReadColumns(cells);
                    continue;
                }
                if (definition.Points.Count == 1024) throw new ArgumentException("항목은 1024개까지 지정하세요.");
                if (cells.Skip(columns.Count).Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    throw new ArgumentException("제목이 없는 열에 값이 있어요.");
                string Get(string key) => columns.TryGetValue(key, out var index) && index < cells.Length ? cells[index].Trim() : "";

                var product = Get("product");
                if (product.Length > 0)
                {
                    if (product.Length > 128 || product.Any(char.IsControl) || definition.Name.Length > 0 && definition.Name != product)
                        throw new ArgumentException("제품명은 128자 이내로 한 가지 이름만 입력하세요.");
                    definition.Name = product;
                }
                if (Get("unitId") is { Length: > 0 } id)
                {
                    if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var unitId) || unitId is < 1 or > 247 ||
                        definition.UnitId != 0 && definition.UnitId != unitId)
                        throw new ArgumentException("장치 ID는 1–247 중 한 가지 번호만 입력하세요.");
                    definition.UnitId = unitId;
                }
                var point = new ModbusSensorPoint
                {
                    Area = Area(Get("area")), Address = Address(Get("address")), Name = Get("name"),
                    ValueType = ValueType(Get("valueType")), Scale = Scale(Get("scale")), Unit = Get("unit"),
                    InitialValue = Get("initialValue") is { Length: > 0 } value ? value : "0",
                    SwapBytes = Flag(Get("swapBytes"), "swapBytes"), SwapWords = Flag(Get("swapWords"), "swapWords"),
                    Writable = Flag(Get("writable"), "writable")
                };
                if (Get("bitFields") is { Length: > 0 } bits) point.BitFields = ParseFields(bits);
                ModbusSensorDefinition.ValidatePoint(point, occupied);
                definition.Points.Add(point);
            }
            catch (ArgumentException ex)
            {
                var reason = ex.ParamName switch
                {
                    nameof(ModbusItemDefinition.Address) => "32비트 항목의 두 번째 주소까지 65535 이내여야 해요.",
                    nameof(ModbusItemDefinition.Name) => "이름은 줄바꿈 없이 128자 이내로 입력하세요.",
                    nameof(ModbusItemDefinition.Unit) => "단위는 줄바꿈 없이 32자 이내로 입력하세요.",
                    "value" => "초기값을 자료형과 배율에 맞는 표시 단위로 입력하세요.",
                    _ => ex.Message
                };
                throw new InvalidDataException($"{number}행 · {reason}", ex);
            }
        }
        if (definition.Points.Count == 0) throw new InvalidDataException("열 제목과 한 행 이상의 항목을 입력하세요.");
        if (definition.Name.Length == 0) definition.Name = Path.GetFileNameWithoutExtension(fileName);
        if (definition.UnitId == 0) definition.UnitId = 1;
        definition.ValidateHeader();
        return definition;
    }

    private static Dictionary<string, int> ReadColumns(string[] cells)
    {
        var columns = new Dictionary<string, int>();
        for (var i = 0; i < cells.Length; i++)
        {
            var key = cells[i].Trim().Replace(" ", "").Replace("_", "").ToLowerInvariant() switch
            {
                "area" or "fc" or "영역" or "기능코드" => "area",
                "address" or "주소" or "전송주소" => "address",
                "name" or "이름" or "항목명" => "name",
                "valuetype" or "type" or "자료형" => "valueType",
                "scale" or "배율" => "scale",
                "unit" or "단위" => "unit",
                "bitfields" or "bits" or "비트필드" or "비트" => "bitFields",
                "initialvalue" or "초기값" => "initialValue",
                "swapbytes" or "바이트교환" => "swapBytes",
                "swapwords" or "워드교환" => "swapWords",
                "writable" or "쓰기허용" => "writable",
                "product" or "productname" or "제품명" => "product",
                "unitid" or "장치id" => "unitId",
                _ => throw new ArgumentException($"{i + 1}열 제목을 확인하세요. 지원하지 않는 열은 제외하세요.")
            };
            if (!columns.TryAdd(key, i)) throw new ArgumentException($"{key} 열이 중복돼요.");
        }
        foreach (var key in new[] { "area", "address", "name" })
            if (!columns.ContainsKey(key)) throw new ArgumentException($"{key} 열을 추가하세요.");
        return columns;
    }

    private static int Area(string text) => text.ToUpperInvariant() switch
    {
        "1" or "01" or "FC01" => 1, "2" or "02" or "FC02" => 2,
        "3" or "03" or "FC03" => 3, "4" or "04" or "FC04" => 4,
        _ => throw new ArgumentException("영역은 FC01–FC04 또는 1–4로 입력하세요.")
    };

    private static int Address(string text)
    {
        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!ushort.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out var address))
            throw new ArgumentException("전송 주소는 0–65535 또는 0x로 시작하는 16진수로 입력하세요.");
        return address;
    }

    private static ModbusValueType ValueType(string text) => text.ToLowerInvariant() switch
    {
        "" or "uint16" or "u16" => ModbusValueType.UInt16,
        "int16" or "i16" or "s16" => ModbusValueType.Int16,
        "uint32" or "u32" => ModbusValueType.UInt32,
        "int32" or "i32" or "s32" => ModbusValueType.Int32,
        "float32" or "float" or "f32" => ModbusValueType.Float32,
        _ => throw new ArgumentException("자료형은 UInt16, Int16, UInt32, Int32, Float32 중에서 선택하세요.")
    };

    private static double Scale(string text)
    {
        if (text.Length == 0) return 1;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) || !double.IsFinite(scale) || scale == 0)
            throw new ArgumentException("배율은 0이 아닌 유한한 숫자로 입력하세요. 소수점은 마침표를 쓰세요.");
        return scale;
    }

    private static bool Flag(string text, string key) => text.ToLowerInvariant() switch
    {
        "1" or "true" => true,
        "" or "0" or "false" => false,
        _ => throw new ArgumentException($"{key} 값은 true/false 또는 1/0으로 입력하세요.")
    };

    private static ModbusBitField[] ParseFields(string text)
    {
        var fields = new List<ModbusBitField>();
        foreach (var entry in text.Split(';', StringSplitOptions.TrimEntries))
        {
            var pair = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            var range = pair[0].Split('-', StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || range.Length > 2 ||
                !byte.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from) ||
                !byte.TryParse(range[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var to))
                throw new ArgumentException("비트 필드를 0=운전;4-6=모드 형식으로 입력하세요.");
            fields.Add(new() { Name = pair[1], Offset = from, Width = to - from + 1 });
        }
        return fields.ToArray();
    }

    private static IEnumerable<(int, string[])> ReadText(Stream input, string delimiter, CancellationToken token)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), leaveOpen: true);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            number++;
            if (line.Length > 8192) throw new InvalidDataException($"{number}행이 너무 길어요. 한 행은 8192자까지 읽을 수 있어요.");
            if (line.All(c => c == delimiter[0] || char.IsWhiteSpace(c))) continue;
            // One physical line per point. Control characters are invalid in names and units.
            using var parser = new TextFieldParser(new StringReader(line));
            parser.SetDelimiters(delimiter);
            string[]? cells;
            try { cells = parser.ReadFields(); }
            catch (MalformedLineException ex) { throw new InvalidDataException($"{number}행 · 따옴표와 구분 기호를 확인하세요.", ex); }
            if (cells is not null) yield return (number, cells);
        }
    }
}

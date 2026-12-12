using System.Text.Json;
using System.Text.Json.Serialization;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Modbus;

// Declarative data only: imports never run scripts, open ports or transmit.
public sealed class ModbusSensorDefinition
{
    [JsonRequired] public int SchemaVersion { get; set; }
    [JsonRequired] public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    [JsonRequired] public int UnitId { get; set; }
    public int ResponseDelayMs { get; set; }
    [JsonRequired] public List<ModbusSensorPoint> Points { get; set; } = [];
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }, MaxDepth = 16, WriteIndented = true
    };
    public static ModbusSensorDefinition Parse(string json)
    {
        if (json.Length > 262144) throw new ArgumentException("JSON must be at most 256 Ki characters.");
        // Reject duplicate properties instead of silently using the last value from AI output.
        using var document = JsonDocument.Parse(json, new() { MaxDepth = 16 });
        CheckKeys(document.RootElement);
        var definition = JsonSerializer.Deserialize<ModbusSensorDefinition>(json, JsonOptions)
            ?? throw new ArgumentException("A sensor object is required.");
        definition.Validate();
        return definition;
    }
    private static void CheckKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new ArgumentException($"Duplicate property: {property.Name}");
                CheckKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) CheckKeys(child);
    }
    public void Validate()
    {
        ValidateHeader();
        var occupied = new HashSet<(int, int)>();
        foreach (var point in Points) ValidatePoint(point, occupied);
    }

    internal void ValidateHeader()
    {
        if (SchemaVersion != 1) throw new ArgumentException("schemaVersion must be 1.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || Source is null || Source.Length > 1024)
            throw new ArgumentException("Enter a name (1–128 characters) and source (up to 1024 characters).");
        if (UnitId is < 1 or > 247 || ResponseDelayMs is < 0 or > 1000)
            throw new ArgumentException("unitId: 1–247; responseDelayMs: 0–1000.");
        if (Points is null || Points.Count is < 1 or > 1024) throw new ArgumentException("Define 1–1024 points.");
    }

    internal static void ValidatePoint(ModbusSensorPoint point, HashSet<(int, int)> occupied)
    {
        if (point is null || point.Area is < 1 or > 4) throw new ArgumentException("area must be a read function: 1, 2, 3 or 4.");
        var item = point.Item();
        if (string.IsNullOrWhiteSpace(item.Name)) throw new ArgumentException("항목 이름을 입력하세요.");
        if (point.Area is 2 or 4 && point.Writable) throw new ArgumentException("영역 2·4는 쓰기 허용을 끄세요.");
        _ = ModbusItemCodec.Encode(point.InitialValue, item, point.Area <= 2);
        if (point.BitFields is { } fields)
        {
            if (point.Area <= 2 || point.ValueType == ModbusValueType.Float32 || fields.Length is < 1 or > 32)
                throw new ArgumentException("bitFields는 정수 레지스터에 1–32개만 지정하세요.");
            uint used = 0;
            foreach (var field in fields)
            {
                if (field is null || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > ModbusItemDefinition.MaximumNameLength ||
                    field.Name.Any(char.IsControl) || field.Offset < 0 || field.Width < 1 || (long)field.Offset + field.Width > 16 * item.RegisterCount)
                    throw new ArgumentException("비트 이름과 범위를 확인하세요. 비트 번호는 0부터 시작해요.");
                if ((used & field.Mask) != 0) throw new ArgumentException("비트 범위가 겹쳐요.");
                used |= field.Mask;
            }
        }
        for (var n = 0; n < item.RegisterCount; n++)
            if (!occupied.Add((point.Area, point.Address + n))) throw new ArgumentException($"FC{point.Area:00} 주소 {point.Address + n}가 겹쳐요.");
    }
}

public sealed class ModbusBitField
{
    [JsonRequired] public string Name { get; set; } = "";
    [JsonRequired] public int Offset { get; set; }
    public int Width { get; set; } = 1;
    internal uint Mask => (uint)((1UL << Width) - 1) << Offset;
    public uint Extract(uint raw) => (raw & Mask) >> Offset;
}

public sealed class ModbusSensorPoint
{
    [JsonRequired] public string Name { get; set; } = "";
    [JsonRequired] public int Area { get; set; }
    [JsonRequired] public int Address { get; set; }
    public ModbusValueType ValueType { get; set; } = ModbusValueType.UInt16;
    public double Scale { get; set; } = 1;
    public string Unit { get; set; } = "";
    public bool SwapBytes { get; set; }
    public bool SwapWords { get; set; }
    public bool Writable { get; set; }
    [JsonRequired] public string InitialValue { get; set; } = "";
    private ModbusBitField[]? _bitFields;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModbusBitField[]? BitFields
    {
        get => _bitFields;
        set => _bitFields = value ?? throw new ArgumentException("bitFields 배열을 지정하거나 필드를 생략하세요.");
    }
    public ModbusItemDefinition Item() => new()
    {
        Name = Name, Address = Address, ValueType = ValueType, Scale = Scale, Unit = Unit,
        SwapBytes = SwapBytes, SwapWords = SwapWords, Access = Writable ? ModbusItemAccess.ReadWrite : ModbusItemAccess.ReadOnly
    };
}

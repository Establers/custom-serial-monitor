using System.Text.Json;
using System.Text.Json.Serialization;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Models;

// A portable RTU setup is deliberately narrower than a tab or serial profile.
internal sealed record ModbusLineSettings(int BaudRate, int DataBits, SerialParityMode Parity, SerialStopBitsMode StopBits)
{
    public static ModbusLineSettings From(SerialPortConfiguration port) =>
        new(port.BaudRate, port.DataBits, port.Parity, port.StopBits);

    public string Summary => $"{BaudRate} bps · {DataBits}{Parity.ToString()[0]}{StopBits switch
        { SerialStopBitsMode.One => "1", SerialStopBitsMode.Two => "2", _ => "1.5" }}";
}

// Keep the product's own ID and manual examples intact. The observed IDs
// belong to this tab and can differ from the simulator's default ID.
internal sealed record ModbusSetupProduct(int[] UnitIds, JsonElement Definition)
{
    // Outer indentation must not count against the standalone product size limit.
    internal ModbusSensorDefinition Product { get; } = ModbusSensorDefinition.Parse(
        JsonSerializer.Serialize(Definition, ModbusDeviceLibrary.CompactOptions));
}

internal sealed record ModbusSetup(string Format, bool SingleRange, ModbusPollingSettings Reads,
    ModbusCommandSettings? Commands, ModbusLineSettings? Line)
{
    public const string CurrentFormat = "SerialMonitor.ModbusRTU.v2";
    private const string LegacyFormat = "SerialMonitor.ModbusRTU.v1";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModbusSetupProduct[]? Products { get; init; }

    public void Validate()
    {
        var legacy = Format == LegacyFormat;
        if (Reads is null || (legacy ? Products is not null : Format != CurrentFormat || Products is null))
            throw new ArgumentException(nameof(Format));
        var ids = new HashSet<int>();
        foreach (var product in Products ?? [])
        {
            if (product?.UnitIds is not { Length: > 0 and <= 247 } ||
                product.UnitIds.Any(id => id is < 1 or > 247 || !ids.Add(id)))
                throw new ArgumentException(nameof(Products));
        }
        Reads.Validate();
        Commands?.Validate();
        if (Reads.Groups.Count == 0 && Commands?.Commands.Count is not > 0 && ids.Count == 0 && (legacy || Line is null))
            throw new ArgumentException(nameof(Reads));
        if (SingleRange && (Reads.Groups.Count != 1 || !Reads.Groups[0].Enabled || Reads.SelectedGroupId != Reads.Groups[0].Id))
            throw new ArgumentException(nameof(SingleRange));
        if (Reads.SelectedGroupId is { } group && !Reads.Groups.Any(g => g.Id == group))
            throw new ArgumentException(nameof(Reads.SelectedGroupId));
        if (Commands?.SelectedCommandId is { } cmd && !Commands.Commands.Any(c => c.Id == cmd))
            throw new ArgumentException(nameof(Commands.SelectedCommandId));
        if (Line is { } line && (line.BaudRate is < 1 or > 10_000_000 || line.DataBits != 8 ||
            !Enum.IsDefined(line.Parity) || !Enum.IsDefined(line.StopBits)))
            throw new ArgumentException(nameof(Line));
    }
}

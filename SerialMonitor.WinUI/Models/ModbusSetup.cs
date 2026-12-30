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

// The test editor is portable. A queued fault or running session is not.
internal sealed record ModbusSimulatorSetup(ModbusResponseTestMode TestMode, int ExtraDelayMs)
{
    internal void Validate()
    {
        if (!Enum.IsDefined(TestMode) || (TestMode == ModbusResponseTestMode.Delay
                ? ExtraDelayMs is < 1 or > ModbusResponseTest.MaximumDelayMs : ExtraDelayMs != 0))
            throw new ArgumentException(nameof(ModbusSimulatorSetup));
    }
}

// Keep the product's own ID and manual examples intact. The observed IDs
// belong to this tab and can differ from the simulator's default ID.
internal sealed record ModbusSetupProduct(int[] UnitIds, JsonElement Definition)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModbusSimulatorSetup? Simulator { get; init; }

    // A separate export choice. This is never written alongside the original.
    [JsonIgnore]
    internal ModbusSetupProduct? WithLastValues { get; init; }

    // Outer indentation must not count against the standalone product size limit.
    internal ModbusSensorDefinition Product { get; } = ModbusSensorDefinition.Parse(
        JsonSerializer.Serialize(Definition, ModbusDeviceLibrary.CompactOptions));
}

internal sealed record ModbusSetupOmission(string Section, string Reason, string? Name = null);

internal sealed record ModbusSetup(string Format, bool SingleRange, ModbusPollingSettings Reads,
    ModbusCommandSettings? Commands, ModbusLineSettings? Line)
{
    [JsonIgnore]
    internal List<ModbusSetupOmission> Omissions { get; init; } = [];

    private const string SimulatorFormat = "SerialMonitor.ModbusRTU.v3";
    private const string LinkedFormat = "SerialMonitor.ModbusRTU.v2";
    private const string LegacyFormat = "SerialMonitor.ModbusRTU.v1";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModbusSetupProduct[]? Products { get; init; }

    // Keep files without a simulator readable by v2 clients.
    internal static string FormatFor(ModbusSetupProduct[] products) =>
        products.Any(p => p.Simulator is not null) ? SimulatorFormat : LinkedFormat;

    public void Validate()
    {
        var legacy = Format == LegacyFormat;
        if (Reads is null || (legacy ? Products is not null : Products is null || Format is not (SimulatorFormat or LinkedFormat)))
            throw new ArgumentException(nameof(Format));
        var ids = new HashSet<int>();
        var hasSimulator = false;
        foreach (var product in Products ?? [])
        {
            if (product?.UnitIds is not { Length: <= 247 } ||
                product.UnitIds.Any(id => id is < 1 or > 247 || !ids.Add(id)) ||
                (product.UnitIds.Length == 0 && product.Simulator is null))
                throw new ArgumentException(nameof(Products));
            if (product.Simulator is not { } simulator) continue;
            if (hasSimulator) throw new ArgumentException(nameof(Products));
            simulator.Validate();
            hasSimulator = true;
        }
        if (hasSimulator != (Format == SimulatorFormat)) throw new ArgumentException(nameof(Format));
        Reads.Validate();
        Commands?.Validate();
        if (Reads.Groups.Count == 0 && Commands?.Commands.Count is not > 0 && ids.Count == 0 && !hasSimulator && (legacy || Line is null))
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

namespace SerialMonitor.WinUI.Models;

// A portable RTU setup is deliberately narrower than a tab or serial profile.
internal sealed record ModbusLineSettings(int BaudRate, int DataBits, SerialParityMode Parity, SerialStopBitsMode StopBits)
{
    public static ModbusLineSettings From(SerialPortConfiguration port) =>
        new(port.BaudRate, port.DataBits, port.Parity, port.StopBits);

    public string Summary => $"{BaudRate} bps · {DataBits}{Parity.ToString()[0]}{StopBits switch
        { SerialStopBitsMode.One => "1", SerialStopBitsMode.Two => "2", _ => "1.5" }}";
}

internal sealed record ModbusSetup(string Format, bool SingleRange, ModbusPollingSettings Reads,
    ModbusCommandSettings? Commands, ModbusLineSettings? Line)
{
    public const string CurrentFormat = "SerialMonitor.ModbusRTU.v1";

    public void Validate()
    {
        if (Format != CurrentFormat || Reads is null) throw new ArgumentException(nameof(Format));
        Reads.Validate();
        Commands?.Validate();
        if (Reads.Groups.Count == 0 && Commands?.Commands.Count is not > 0)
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

namespace SerialMonitor.WinUI.Services;

public enum ModbusResponseTestMode { Delay, Drop, InvalidCrc, IllegalAddress, Busy }
public enum ModbusResponseTestPhase { Waiting, Applying, Completed }

// Immutable UI snapshot. One test belongs to one running simulator session.
public sealed record ModbusResponseTest(ModbusResponseTestMode Mode, int DelayMs, long ArmedAt,
    ModbusResponseTestPhase Phase = ModbusResponseTestPhase.Waiting)
{
    public const int MaximumDelayMs = 5000;
    internal byte? ExceptionCode => Mode switch
    {
        ModbusResponseTestMode.IllegalAddress => 2,
        ModbusResponseTestMode.Busy => 6,
        _ => null
    };
}

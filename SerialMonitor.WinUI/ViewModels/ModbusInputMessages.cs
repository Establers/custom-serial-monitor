using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal static class ModbusInputMessages
{
    // Keep protocol exceptions intact. Translate field constraints only at the UI boundary.
    internal static string Describe(Exception error) => error switch
    {
        ArgumentOutOfRangeException { ParamName: nameof(ModbusMonitorSettings.UnitId) } =>
            UiText.Get("ModbusInputUnitId", "Enter a device ID from 1 to 247."),
        ArgumentOutOfRangeException { ParamName: nameof(ModbusMonitorSettings.Address) } =>
            UiText.Get("ModbusInputAddress", "Use addresses 0–65535. Include all registers of the item."),
        ArgumentOutOfRangeException { ParamName: nameof(ModbusMonitorSettings.Quantity) } =>
            UiText.Get("ModbusInputQuantity", "Check the count for this function and keep the end address at or below 65535."),
        ArgumentOutOfRangeException { ParamName: nameof(ModbusMonitorSettings.IntervalMs) } =>
            UiText.Get("ModbusInputIntervalMs", "Enter a polling interval from 100 to 60000 ms."),
        ArgumentOutOfRangeException { ParamName: nameof(ModbusMonitorSettings.Scale) } =>
            UiText.Get("ModbusInputScale", "Enter a finite scale, for example 1 or 0.1."),
        _ => error.Message
    };
}

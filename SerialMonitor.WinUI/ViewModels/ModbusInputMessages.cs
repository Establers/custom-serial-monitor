using System.Globalization;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal static class ModbusInputMessages
{
    // Show the same field-specific correction in the live preview and both editors.
    internal static string? ParseReadSettings(string unitText, int functionIndex, string addressText,
        string quantityText, string intervalText, string timeoutText, string scaleText, out ModbusMonitorSettings settings)
    {
        settings = null!;
        if (!ModbusRtuViewModel.TryNumber(unitText, out var unit) || unit is < 1 or > 247)
            return UiText.Get("ModbusInputUnitId", "Enter a device ID from 1 to 247.");
        if (functionIndex is < 0 or > 3)
            return UiText.Get("ModbusInputFunction", "Select the data area to read.");
        if (!ModbusRtuViewModel.TryNumber(addressText, out var address) || address > 65535)
            return UiText.Get("ModbusInputStart", "Enter a start address from 0 to 65535.");
        var limit = Math.Min(functionIndex <= 1 ? 2000 : 125, 65536 - address);
        if (!ModbusRtuViewModel.TryNumber(quantityText, out var quantity) || quantity < 1 || quantity > limit)
            return UiText.Format("ModbusInputCountAtAddress", "FC{0:00} at {1} · Read 1–{2} (last address ≤ 65535).",
                functionIndex + 1, address, limit);
        if (!int.TryParse(intervalText, NumberStyles.None, CultureInfo.InvariantCulture, out var interval) || interval is < 100 or > 60000)
            return UiText.Get("ModbusInputIntervalMs", "Enter a polling interval from 100 to 60000 ms.");
        if (!int.TryParse(timeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) || timeout is < 100 or > 10000)
            return UiText.Get("ModbusInputTimeout", "Enter a response timeout from 100 to 10000 ms.");
        if ((!double.TryParse(scaleText, NumberStyles.Float, CultureInfo.CurrentCulture, out var scale) &&
             !double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out scale)) || !double.IsFinite(scale))
            return UiText.Get("ModbusInputScale", "Enter a finite scale, for example 1 or 0.1.");
        settings = new() { UnitId = unit, Function = (byte)(functionIndex + 1), Address = address, Quantity = quantity,
            IntervalMs = interval, TimeoutMs = timeout, Scale = scale };
        return null;
    }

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

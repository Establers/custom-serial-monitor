using System.Globalization;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ModbusRtuViewModel
{
    private string _rangeAlert = "";
    public string RangeAlert => _rangeAlert;
    internal event Action? MonitoringRefreshed;
    internal ModbusTelemetry? Telemetry => (_service as IModbusTelemetrySource)?.Telemetry;
    internal RegisterChannel? SelectedChannel => SelectedRow is { } row && _displaySettings is { } settings
        ? RegisterChannel.Create(settings, row.Address) : null;
    internal void ReportHistoryError(string message) => Error = message;

    private void RefreshMonitoringDetails()
    {
        if (Telemetry is not { } telemetry) return;
        var alerts = telemetry.Alerts();
        var latest = alerts.MaxBy(a => a.Sample.Time);
        var summary = latest is null ? "" : UiText.Format("RangeSummary",
            "⚠ Out of range ({0}) · ID {1} · FC{2:00} · address {3} · {4:G7} {5} · {6:HH:mm:ss}",
            alerts.Length, latest.Channel.Request.UnitId, latest.Channel.Request.Function, latest.Channel.Address,
            latest.Sample.Value, latest.Channel.Unit, latest.Sample.Time);
        if (SetProperty(ref _rangeAlert, summary, nameof(RangeAlert))) NotifyMonitorSummary();
        MonitoringRefreshed?.Invoke();
    }

    internal static string DescribeDevice(DeviceReport d)
    {
        var age = d.LastSuccess is { } at
            ? UiText.Format("DeviceLastGood", "Last OK {0:N0} s ago", Math.Max(0, Math.Floor((DateTimeOffset.Now - at).TotalSeconds)))
            : T("NoResponse", "No valid response");
        return UiText.Format("DeviceSuccess",
            "ID {0} · OK {1:P1} ({2}/{3}) · consecutive failures {4} · {5}", d.Unit,
            (double)d.Success / (d.Success + d.Failures), d.Success, d.Success + d.Failures, d.Consecutive, age)
            + "\n" + TimingPresentation.Format(d.Times);
    }

    internal static bool TryRange(string low, string high, out RegisterRange range)
    {
        range = default;
        static bool Parse(string text, out double? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) ||
                !double.IsFinite(number)) return false;
            value = number;
            return true;
        }
        if (!Parse(low, out var min) || !Parse(high, out var max) || min > max) return false;
        range = new(min, max);
        return true;
    }
}

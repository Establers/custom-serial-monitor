using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using Windows.Foundation;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusHistoryDialog : ContentDialog
{
    private readonly RegisterChannel? _channel;
    private readonly ModbusTelemetry? _source;
    private readonly long _generation;
    private bool _expired;
    private RegisterAlert[] _alerts = [];
    private long _lastSecond = -1;

    public ModbusHistoryDialog(ModbusRtuViewModel model)
    {
        InitializeComponent();
        _source = model.Telemetry;
        _generation = _source?.ConnectionGeneration ?? 0;
        _channel = model.SelectedChannel;
        if (_channel is { } c && _source is not null)
        {
            Channel.Text = UiText.Format("HistoryAddress", "ID {0} · FC{1:00} · address {2} · {3} {4}",
                c.Request.UnitId, c.Request.Function, c.Address, c.Type, c.Unit);
            var limits = _source.Range(c);
            Low.Text = limits.Minimum?.ToString() ?? "";
            High.Text = limits.Maximum?.ToString() ?? "";
        }
        else
        {
            Channel.Text = UiText.Get("HistorySelect", "Select a complete value in the register table to view history.");
            Trend.Visibility = Visibility.Collapsed;
        }
        // Opened can precede the first layout pass. Redraw once the canvas
        // has an actual width, even for a stopped or disconnected monitor.
        Chart.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 6 || args.NewSize.Width == args.PreviousSize.Width) return;
            _lastSecond = -1;
            Refresh();
        };
        Opened += (_, _) => { model.MonitoringRefreshed += Refresh; Refresh(); };
        Closed += (_, _) => model.MonitoringRefreshed -= Refresh;
    }

    private bool ConnectionChanged()
    {
        if (_expired) return true;
        if (_source is null || _source.ConnectionGeneration == _generation) return false;
        _expired = true;
        _alerts = [];
        Channel.Text = UiText.Get("HistoryConnectionChanged",
            "The connection changed. Close this window and reopen history for the current connection.");
        Trend.Visibility = Alerts.Visibility = Acknowledge.Visibility =
            DeviceHint.Visibility = Devices.Visibility = Visibility.Collapsed;
        return true;
    }

    private void Refresh()
    {
        var second = Environment.TickCount64 / 1000;
        if (_source is null || ConnectionChanged() || _lastSecond == second) return;
        _lastSecond = second;
        var alerts = _source.Alerts();
        var devices = _source.Reports();
        var samples = _channel is null ? Array.Empty<RegisterSample>() : _source.History(_channel);
        if (ConnectionChanged()) return;
        _alerts = alerts;
        Alerts.Visibility = Acknowledge.Visibility = _alerts.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Alerts.Text = string.Join("\n", _alerts.Select(a =>
            $"⚠ {a.Sample.Time:HH:mm:ss}  ID {a.Channel.Request.UnitId} · FC{a.Channel.Request.Function:00} · " +
            $"@{a.Channel.Address}  {a.Sample.Value:G7} {a.Channel.Unit}  [{a.Range.Minimum} … {a.Range.Maximum}]"));
        Devices.Text = string.Join("\n\n", devices.Select(ModbusRtuViewModel.DescribeDevice));
        if (_channel is null) return;
        Chart.Children.Clear();
        if (samples.Length == 0)
        {
            Delta.Text = UiText.Get("ModbusMonitorNoValue", "Not read");
            PlotScale.Text = Period.Text = "";
            return;
        }

        var current = samples[^1].Value;
        var change = samples.Length > 1 ? current - samples[^2].Value : double.NaN;
        Delta.Text = samples.Length < 2 ? $"{current:G9} {_channel.Unit}" :
            $"{samples[^2].Value:G9} → {current:G9} {_channel.Unit}    Δ " +
            (double.IsFinite(change) ? change.ToString("G9") : "—");
        Period.Text = UiText.Format("HistoryPeriod", "{0:HH:mm:ss.fff} → {1:HH:mm:ss.fff} · {2} successful reads in order",
            samples[0].Time, samples[^1].Time, samples.Length);
        var values = samples.Select(s => s.Value).Where(double.IsFinite).ToArray();
        if (values.Length == 0) { PlotScale.Text = "—"; return; }
        var min = values.Min();
        var max = values.Max();
        PlotScale.Text = $"↑ {max:G7}     ↓ {min:G7}";
        if (Chart.ActualWidth <= 6) return;
        // Normalize first so opposite large scaled values cannot overflow the plot.
        var scale = Math.Max(Math.Abs(min), Math.Abs(max));
        Polyline? segment = null;
        for (var i = 0; i < samples.Length; i++)
        {
            var value = samples[i].Value;
            if (!double.IsFinite(value)) { segment = null; continue; }
            var x = 3 + (Chart.ActualWidth - 6) * i / Math.Max(1, samples.Length - 1);
            var ratio = max == min ? 0.5 : (value / scale - min / scale) / (max / scale - min / scale);
            var y = 3 + (Chart.Height - 6) * (1 - ratio);
            if (segment is null)
            {
                segment = new Polyline { Stroke = LineColor.Foreground, StrokeThickness = 2 };
                Chart.Children.Add(segment);
                var marker = new Ellipse { Width = 6, Height = 6, Fill = LineColor.Foreground };
                Canvas.SetLeft(marker, x - 3);
                Canvas.SetTop(marker, y - 3);
                Chart.Children.Add(marker);
            }
            segment.Points.Add(new Point(x, y));
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs args)
    {
        if (_source is null || _channel is null || ConnectionChanged()) return;
        Feedback.Text = !ModbusRtuViewModel.TryRange(Low.Text, High.Text, out var range)
            ? UiText.Get("RangeInvalid", "Enter finite numbers with minimum ≤ maximum.")
            : !_source.SetRange(_generation, _channel, range) ? UiText.Get("RangeFull", "Up to 128 ranges per connection.")
            : range == default ? UiText.Get("RangeOff", "Range cleared.")
            : UiText.Get("RangeOn", "Applied from the next read.");
        _lastSecond = -1;
        Refresh();
    }

    private void Acknowledge_Click(object sender, RoutedEventArgs args)
    {
        if (_source is null || ConnectionChanged()) return;
        foreach (var alert in _alerts) _source.Acknowledge(_generation, alert);
        _lastSecond = -1;
        Refresh();
    }
}

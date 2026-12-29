using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    internal static ComboBox TabSelector(string name) => new()
    {
        Name = name, Style = (Style)Application.Current.Resources["CompactComboBoxStyle"],
        HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0
    };

    internal static Grid ConnectionField(string label, FrameworkElement input, Button? action = null) =>
        ConnectionField(new TextBlock { Text = label }, input, action);

    internal static ComboBox AddSerialEngineField(StackPanel form, SerialEngine initial, bool editable)
    {
        var engine = TabSelector("TabSerialEngine");
        engine.ItemsSource = new[] { UiText.Get("TabEngineRjcp", "RJCP (default)"), "Win32 (Windows API)" };
        engine.SelectedIndex = initial == SerialEngine.Win32 ? 1 : 0;
        engine.IsEnabled = editable;
        form.Children.Add(ConnectionField(UiText.Get("TabEngineLabel", "Serial engine"), engine));
        return engine;
    }

    internal static SerialEngine SelectedEngine(ComboBox engine) =>
        engine.SelectedIndex == 1 ? SerialEngine.Win32 : SerialEngine.Rjcp;

    internal static Grid ConnectionField(TextBlock label, FrameworkElement input, Button? action = null)
    {
        label.Name = input.Name + "Label";
        return CompactForm.Row(label, input, shortLabel: true, action);
    }

    internal static Grid TabFieldPair(FrameworkElement left, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    // The controls edit a detached configuration, even while the underlying port is live.
    internal sealed class TabSerialFormat
    {
        public Expander Panel { get; }
        public SerialPortConfiguration Configuration { get; private set; }

        public TabSerialFormat(SerialPortConfiguration initial, bool editable)
        {
            Configuration = initial;
            var parityModes = Enum.GetValues<SerialParityMode>();
            var stopBitsModes = Enum.GetValues<SerialStopBitsMode>();
            var handshakeModes = Enum.GetValues<SerialHandshakeMode>();
            var bits = TabSelector("TabDataBits");
            bits.ItemsSource = new[] { 5, 6, 7, 8 };
            bits.SelectedItem = initial.DataBits;
            var parity = TabSelector("TabParity");
            parity.ItemsSource = parityModes.Select(p => $"{p} ({MainViewModel.FormatParityCode(p)})").ToArray();
            parity.SelectedIndex = Array.IndexOf(parityModes, initial.Parity);
            var stop = TabSelector("TabStopBits");
            stop.ItemsSource = stopBitsModes.Select(MainViewModel.FormatStopBitsCode).ToArray();
            stop.SelectedIndex = Array.IndexOf(stopBitsModes, initial.StopBits);
            var flow = TabSelector("TabHandshake");
            flow.ItemsSource = handshakeModes.Select(FlowLabel).ToArray();
            flow.SelectedIndex = Array.IndexOf(handshakeModes, initial.Handshake);
            bits.IsEnabled = parity.IsEnabled = stop.IsEnabled = flow.IsEnabled = editable;
            var fields = new StackPanel { Spacing = 6 };
            fields.Children.Add(ConnectionField(UiText.Get("TabDataBits", "Data bits"), bits));
            fields.Children.Add(ConnectionField(UiText.Get("TabParity", "Parity"), parity));
            fields.Children.Add(ConnectionField(UiText.Get("TabStopBits", "Stop bits"), stop));
            fields.Children.Add(ConnectionField(UiText.Get("TabFlow", "Flow control"), flow));
            Panel = new Expander
            {
                Name = "TabSerialFormat", Style = (Style)Application.Current.Resources["CompactExpanderStyle"],
                Content = fields, Header = Summary(initial)
            };

            void Update(object sender, SelectionChangedEventArgs args)
            {
                if (bits.SelectedItem is not int dataBits || parity.SelectedIndex < 0 ||
                    stop.SelectedIndex < 0 || flow.SelectedIndex < 0) return;
                var handshake = handshakeModes[flow.SelectedIndex];
                Configuration = initial with
                {
                    DataBits = dataBits, Parity = parityModes[parity.SelectedIndex],
                    StopBits = stopBitsModes[stop.SelectedIndex], Handshake = handshake,
                    RtsToggleOnTransmit = initial.RtsToggleOnTransmit && !SerialControlLinePolicy.UsesRtsHandshake(handshake)
                };
                Panel.Header = Summary(Configuration);
            }
            bits.SelectionChanged += Update;
            parity.SelectionChanged += Update;
            stop.SelectionChanged += Update;
            flow.SelectionChanged += Update;
        }

        private static string Summary(SerialPortConfiguration settings) =>
            UiText.Format("TabFormatSummary", "UART format  {0}-{1}-{2} · Flow control {3}", settings.DataBits,
                MainViewModel.FormatParityCode(settings.Parity), MainViewModel.FormatStopBitsCode(settings.StopBits),
                FlowLabel(settings.Handshake));

        private static string FlowLabel(SerialHandshakeMode mode) => mode switch
        {
            SerialHandshakeMode.None => UiText.Get("TabNoFlow", "None"),
            SerialHandshakeMode.XOn => "XON/XOFF",
            SerialHandshakeMode.Rts => "RTS/CTS",
            SerialHandshakeMode.Dtr => "DTR/DSR",
            SerialHandshakeMode.RtsXOn => "RTS + XON/XOFF",
            SerialHandshakeMode.DtrXOn => "DTR + XON/XOFF",
            SerialHandshakeMode.DtrRts => "DTR + RTS",
            SerialHandshakeMode.DtrRtsXOn => "DTR + RTS + XON/XOFF",
            _ => mode.ToString()
        };
    }
}

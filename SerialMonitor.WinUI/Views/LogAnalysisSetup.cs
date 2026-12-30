using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services.LogAnalysis;
using static SerialMonitor.WinUI.ReviewText;

namespace SerialMonitor.WinUI;

internal static class ReviewText
{
    internal static string Get(string key) => UiText.Get("Review" + key, key);
    internal static string[] Protocols => [Get("Off"), "Modbus RTU", "BACnet MS/TP"];
    internal static ProtocolKind? ProtocolAt(int index) => index switch
    {
        1 => ProtocolKind.ModbusRtu, 2 => ProtocolKind.BacnetMstp, _ => null
    };
    internal static string Printable(string value, int limit = 512)
    {
        var text = value.Length > limit ? value[..limit] + " …" : value;
        if (text.Any(char.IsControl))
            text = string.Concat(text.Select(c => char.IsControl(c) ? $"\\x{(int)c:X2}" : c.ToString()));
        return text;
    }
}

internal sealed class LogAnalysisSetup
{
    internal ContentDialog Dialog { get; }
    internal LogInterpretation Mode { get; private set; } = new(false, false);
    internal ProtocolKind? Protocol { get; private set; }

    internal LogAnalysisSetup(SavedLogSource[] files, int selected, int ruleCount, LogInterpretation? current = null)
    {
        static Style StyleOf(string key) => (Style)Application.Current.Resources[key];
        static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        static Grid Field(string name, FrameworkElement control)
        {
            var grid = new Grid { Style = StyleOf("CompactFormGridStyle") };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var label = new TextBlock { Text = name, Style = StyleOf("CompactShortLabelStyle") };
            grid.Children.Add(label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(control, label);
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            return grid;
        }
        static CheckBox Choice(string label, bool value) => new() { Content = label, IsChecked = value, Style = StyleOf("CompactCheckBoxStyle") };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Label($"{Get("Files")} {files.Length:N0}  ·  {files.Sum(f => f.Length) / 1048576d:N2} MiB  ·  Rules {ruleCount}"));
        var names = files.Take(32).Select((file, i) =>
            (i > 0 && !file.Continues ? $"── {Get("Boundary")} ──\n" : "") + file.Name);
        var overview = string.Join("\n", names) + (files.Length > 32 ? "\n…" : "");
        panel.Children.Add(new ScrollViewer { Content = Label(overview), MaxHeight = 88 });
        var preview = Label(Printable(files[0].Preview));
        preview.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        panel.Children.Add(new Border { Style = StyleOf("InspectorTabHeaderBorderStyle"), Child = preview });
        panel.Children.Add(Label(Get("HexHint")));
        var rx = Choice("RX", current?.RxHex ?? files[0].SuggestRxHex);
        var tx = Choice("TX", current?.TxHex ?? files[0].SuggestTxHex);
        var formats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        formats.Children.Add(rx);
        formats.Children.Add(tx);
        var protocol = new ComboBox { Name = "ReviewProtocol", ItemsSource = Protocols, SelectedIndex = selected,
            Style = StyleOf("CompactFormComboBoxStyle"), HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(Field("HEX", formats));
        panel.Children.Add(Field("Protocol", protocol));
        var range = new TextBox { Style = StyleOf("CompactFormTextBoxStyle"), PlaceholderText = Get("Range") };
        if (current is { } c && (c.From != 1 || c.Through != long.MaxValue)) range.Text = $"{c.From}-{c.Through}";
        Grid rangeRow = Field(Get("RangeLabel"), range);
        panel.Children.Add(rangeRow);
        void Sync()
        {
            protocol.IsEnabled = rx.IsChecked == true || tx.IsChecked == true;
            rangeRow.Visibility = protocol.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }
        rx.Click += (_, _) => Sync();
        tx.Click += (_, _) => Sync();
        Sync();
        panel.Children.Add(Label(Get("ReadOnly")));
        var error = new TextBlock { Style = StyleOf("CompactDialogErrorTextStyle") };
        panel.Children.Add(error);
        Dialog = new ContentDialog
        {
            Title = Get("Title"), Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            Style = StyleOf("CompactContentDialogStyle"), PrimaryButtonText = Get("Start"), CloseButtonText = Get("Cancel")
        };
        Dialog.PrimaryButtonClick += (_, args) =>
        {
            long from = 1, through = long.MaxValue;
            var parts = range.Text.Split('-', StringSplitOptions.TrimEntries);
            if (protocol.IsEnabled && !string.IsNullOrWhiteSpace(range.Text) && (parts.Length != 2 || !long.TryParse(parts[0], out from) ||
                !long.TryParse(parts[1], out through) || from < 1 || through < from))
            {
                args.Cancel = true;
                error.Visibility = Visibility.Visible;
                error.Text = Get("Range");
                return;
            }
            Mode = new(rx.IsChecked == true, tx.IsChecked == true, from, through);
            Protocol = protocol.IsEnabled ? ProtocolAt(protocol.SelectedIndex) : null;
        };
    }
}

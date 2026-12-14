using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI.Views;

public sealed partial class PacketInsightsDialog : ContentDialog
{
    private readonly PacketInsights _data;

    public PacketInsightsDialog(ProtocolViewModel model)
    {
        _data = model.Inspect() ?? throw new InvalidOperationException("Select a packet first.");
        InitializeComponent();
        var frame = _data.Frame;
        Selected.Text = $"#{frame.Id}  {_data.Row.Heading}\n" + UiText.Format("PacketCount",
            "Identical HEX in buffer (including selection) · {0}", _data.Occurrences);
        if (frame is ModbusRtuFrame packet)
        {
            if (_data.Peer is ModbusRtuFrame peer)
            {
                var response = packet.ResponseMatch is null ? peer : packet;
                Pair.Text = $"#{response.ResponseMatch?.RequestId} → #{response.Id}  ·  " +
                    ProtocolPacketPresentation.Exchange(response) + $"\n#{peer.Id}  {Convert.ToHexString(peer.Bytes.Span)}";
            }
            else Pair.Text = UiText.Get("PacketNoPair", "No confirmed counterpart in the buffer.");
            Latency.Text = UiText.Get("PacketTiming", "PC observations · last 2,048 timed normal replies") +
                "\n" + TimingPresentation.Format(_data.Timing);
        }
        else Pair.Visibility = Latency.Visibility = Visibility.Collapsed;

        var reference = _data.Reference;
        Comparison.Text = reference is null ? UiText.Get("PacketPinHint", "Pin a packet, then select another to compare.")
            : UiText.Format("PacketDiff", "A #{0} ({1} B) → B #{2} ({3} B) · Δ {4:+0;-0;0} B · {5} changed offsets",
                reference.Id, reference.Length, frame.Id, frame.Length, frame.Length - reference.Length, _data.Differences.Length);
        var length = Math.Max(reference?.Length ?? 0, frame.Length);
        for (var start = 0; start < length; start += 16)
        {
            if (reference is not null) AppendLine("A", reference, start, length);
            AppendLine("B", frame, start, length);
        }
    }

    private void AppendLine(string label, IProtocolFrame frame, int start, int length)
    {
        Hex.Inlines.Add(new Run { Text = $"{start:X4} {label}  " });
        for (var i = start; i < Math.Min(length, start + 16); i++)
        {
            var cell = new Run { Text = (i < frame.Length ? frame.Bytes.Span[i].ToString("X2") : "--") + " " };
            if (Array.BinarySearch(_data.Differences, i) >= 0)
            {
                cell.Foreground = Comparison.Foreground;
                cell.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            }
            Hex.Inlines.Add(cell);
        }
        Hex.Inlines.Add(new LineBreak());
    }

    private async void Export_Click(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var binary = button.Tag as string == "bin";
            var picker = new FileSavePicker { SuggestedFileName = $"packet-{_data.Frame.Id}" };
            picker.FileTypeChoices.Add(binary ? "BIN" : "JSON", new List<string> { binary ? ".bin" : ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            if (binary) await FileIO.WriteBytesAsync(file, _data.Frame.Bytes.ToArray());
            else await FileIO.WriteTextAsync(file, _data.ExportJson());
            Feedback.Text = UiText.Format("PacketSaved", "Saved {0}", file.Name);
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
        finally { button.IsEnabled = true; }
    }
}

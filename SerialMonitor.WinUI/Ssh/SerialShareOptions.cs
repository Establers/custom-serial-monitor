using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

// Both entry points start with no extra permission. Full control follows one
// tab across explicit COM changes. The ordinary options pin one connection.
internal sealed class SerialShareOptions
{
    private readonly CheckBox _tx;
    private readonly CheckBox _library = Option("ShareLibrary", "SshAgentLibrary", "Share rules, quick commands and event statistics");
    private readonly CheckBox _full = Option("ShareFull", "SshAgentFull", "Allow full control of this serial tab");
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.WrapWholeWords, MaxWidth = 400, FontSize = 12 };
    private bool _connected;
    private bool _previousTx, _previousLibrary;

    public bool CanShare => _connected || Full;
    public bool Full => _full.IsEnabled && _full.IsChecked == true;
    public event Action? Changed;

    public SerialShareOptions(StackPanel form, string txName)
    {
        _tx = Option(txName, "SshAgentTx", "Allow sending commands and capturing RX");
        foreach (var control in new[] { _tx, _library, _full })
        {
            form.Children.Add(control);
            control.Click += (_, _) =>
            {
                if (control == _full)
                {
                    if (Full)
                    {
                        _previousTx = _tx.IsChecked == true;
                        _previousLibrary = _library.IsChecked == true;
                        _tx.IsChecked = _library.IsChecked = true;
                    }
                    else
                    {
                        _tx.IsChecked = _previousTx;
                        _library.IsChecked = _previousLibrary;
                    }
                }
                Refresh();
            };
        }
        form.Children.Add(_hint);
    }

    public void Select(bool connected, bool allowFull)
    {
        _connected = connected;
        _full.IsEnabled = allowFull;
        _tx.IsChecked = _library.IsChecked = _full.IsChecked = false;
        Refresh();
    }

    private void Refresh()
    {
        _tx.IsEnabled = _connected && _full.IsEnabled && !Full;
        _library.IsEnabled = _connected && !Full;
        _hint.Text = Full ? UiText.Get("SshAgentFullHint", "Allows changing ports, control lines, Modbus writes and shared edits. Sharing continues when COM disconnects.")
            : !_connected ? UiText.Get("SshAgentOffline", "Connect the port first or explicitly allow full tab control.")
            : SshUi.ShareScope(_tx, _library);
        Changed?.Invoke();
    }

    public SerialAgentTarget Target(AutomationDeviceState state) =>
        new(state.InstanceId!, state.Port, state.SessionGeneration, !Full && _tx.IsChecked != true,
            Full || _library.IsChecked == true, Full);

    private static CheckBox Option(string name, string key, string fallback) => new()
    {
        Name = name, Style = SshUi.Style("CompactCheckBoxStyle"), IsChecked = false,
        Content = UiText.Get(key, fallback)
    };
}

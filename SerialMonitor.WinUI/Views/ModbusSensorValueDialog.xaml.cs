using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusSensorValueDialog : ContentDialog
{
    private bool _applying;
    public ModbusSensorValueDialog() => InitializeComponent();
    public string Value { get => ValueEditor.Text; set => ValueEditor.Text = value; }
    public Func<string, Task> ApplyValue { get; set; } = _ => Task.FromException(new InvalidOperationException(UiText.Get("ModbusReselectItem", "Select the item again.")));
    private async void Apply_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_applying) { args.Cancel = true; return; }
        var deferral = args.GetDeferral();
        _applying = true; IsPrimaryButtonEnabled = false; ValueEditor.IsReadOnly = true;
        PrimaryButtonText = UiText.Get("ModbusApplyingValue", "Applying…"); ErrorText.Visibility = Visibility.Collapsed;
        try { await ApplyValue(Value); }
        catch (Exception ex)
        {
            args.Cancel = true;
            ErrorText.Text = ex is ArgumentException
                ? UiText.Get("ModbusSensorInputError", "Check the data type, scale and range. Enter a number or a defined value name.")
                : ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
        finally { _applying = false; IsPrimaryButtonEnabled = true; ValueEditor.IsReadOnly = false; PrimaryButtonText = UiText.Get("ModbusApplyValue", "Apply value"); deferral.Complete(); }
    }
    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_applying) args.Cancel = true;
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusDeviceEditorDialog : ContentDialog
{
    private bool _saving;
    public ModbusDeviceEditorDialog() => InitializeComponent();
    // No live binding or parsing during typing/selection. The main preview updates once on save.
    public string Json { get => JsonEditor.Text; set => JsonEditor.Text = value; }
    public Func<string, Task> Save { get; set; } = json => Task.Run(() => { ModbusSensorDefinition.Parse(json); });
    private async void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_saving) { args.Cancel = true; return; }
        var deferral = args.GetDeferral();
        _saving = true; IsPrimaryButtonEnabled = false; JsonEditor.IsReadOnly = true;
        ErrorText.Visibility = Visibility.Collapsed;
        try { await Save(Json); }
        catch (Exception ex)
        {
            args.Cancel = true;
            ErrorText.Text = ex is System.Text.Json.JsonException { LineNumber: long line }
                ? UiText.Format("ModbusJsonLine", "Check the JSON syntax on line {0:N0}.", line + 1)
                : UiText.Format("ModbusJsonSaveError", "Could not save the product. {0}", ex.Message);
            ErrorText.Visibility = Visibility.Visible;
        }
        finally { _saving = false; IsPrimaryButtonEnabled = true; JsonEditor.IsReadOnly = false; deferral.Complete(); }
    }
    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_saving) args.Cancel = true;
    }
}

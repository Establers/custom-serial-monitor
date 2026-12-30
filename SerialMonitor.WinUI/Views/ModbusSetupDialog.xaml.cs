using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusSetupDialog : ContentDialog
{
    private readonly ModbusSetupSelection _selection;
    private readonly bool _importing;
    private readonly Dictionary<ModbusSetupSection, CheckBox> _headers = new();
    internal ModbusSetup Result => _selection.SelectedSetup(UseLastValues.IsChecked == true);

    internal ModbusSetupDialog(ModbusRtuViewModel model, ModbusSetup setup, string? fileName)
    {
        InitializeComponent();
        _importing = fileName is not null;
        Title = _importing ? UiText.Get("ModbusSetupImportTitle", "Import Modbus settings")
            : UiText.Get("ModbusSetupExportTitle", "Export Modbus settings");
        CloseButtonText = UiText.Get("DialogCancel", "Cancel");
        Scope.Text = fileName ?? UiText.Get("ModbusSetupExportScope", "Select the items to share in one JSON file.");
        ToolTipService.SetToolTip(Scope, Scope.Text);
        ToggleAll.Content = UiText.Get("ModbusSetupAll", "Select all");
        ClearAll.Content = UiText.Get("ModbusSetupClear", "Clear all");
        _selection = new(model, setup, _importing);
        Sections.ItemsSource = _selection.Sections;
        foreach (var section in _selection.Sections)
            section.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(section.Count)) UpdateActions();
            };
        UpdateActions();
    }

    private void Section_Loaded(object sender, RoutedEventArgs args)
    {
        // A nullable boolean binding can coerce a partial selection to unchecked.
        if (sender is CheckBox { DataContext: ModbusSetupSection section } box)
        {
            _headers[section] = box;
            box.IsChecked = section.Checked;
        }
    }

    private void Section_Click(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: ModbusSetupSection section } box)
        {
            section.Select(!section.AllAvailableSelected);
            box.IsChecked = section.Checked;
        }
    }

    private void ToggleAll_Click(object sender, RoutedEventArgs args)
    {
        var select = ReferenceEquals(sender, ToggleAll);
        foreach (var section in _selection.Sections) section.Select(select);
    }

    private void UseLastValues_Click(object sender, RoutedEventArgs args) => UpdateActions();

    private void UpdateActions()
    {
        foreach (var (section, box) in _headers) box.IsChecked = section.Checked;
        UseLastValues.Visibility = _selection.CanUseLastValues ? Visibility.Visible : Visibility.Collapsed;
        if (!_selection.CanUseLastValues) UseLastValues.IsChecked = false;
        var count = _selection.Count;
        IsPrimaryButtonEnabled = count > 0;
        ToggleAll.IsEnabled = !_selection.AllSelected;
        ClearAll.IsEnabled = count > 0;
        PrimaryButtonText = _importing
            ? UiText.Format("ModbusSetupApplyCount", "Apply selected ({0})", count)
            : UiText.Format("ModbusSetupSaveCount", "Save selected ({0})…", count);
        Hint.Text = _importing && !ToggleAll.IsEnabled && count == 0 ? UiText.Get("ModbusSetupUnavailable", "No changes available. Disconnect before changing serial settings.")
            : count == 0 ? UiText.Get("ModbusSetupChoose", "Select at least one item.")
            : UseLastValues.IsChecked == true ? UiText.Get("ModbusSetupLastCopy",
                "Only the simulator copy gets the new initial values. The original and monitoring links stay unchanged.")
            : _selection.IncludesSimulator ? (_importing
                ? UiText.Get("ModbusSetupSimulatorImportHint", "Applies initial values and test settings. Start responses and arm tests manually.")
                : UiText.Get("ModbusSetupSimulatorExportHint", "Includes initial values and test settings. Last values and armed tests are excluded."))
            : _importing ? UiText.Get("ModbusSetupImportHint", "Only checked items change. The port stays the same. Nothing is sent.")
            : UiText.Get("ModbusSetupExportHint", "COM port, logs and live values are excluded.");
    }
}

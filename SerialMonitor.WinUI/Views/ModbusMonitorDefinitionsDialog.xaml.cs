using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusMonitorDefinitionsDialog : ContentDialog
{
    private readonly ProtocolViewModel _model;
    private bool _busy;
    private int? _defaultUnit;
    private ModbusDevicePreset[] _products = [];

    public ModbusMonitorDefinitionsDialog(ProtocolViewModel model)
    {
        _model = model;
        InitializeComponent();
        if (model.SelectedFrame?.Frame.Address is byte unitId && unitId is >= 1 and <= 247)
            UnitIdBox.Text = unitId.ToString(CultureInfo.InvariantCulture);
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        SetBusy(true);
        try
        {
            var result = await _model.LoadMonitorCatalogAsync();
            UpdateProducts(result.Items);
            UpdateAssignments(TryGetUnit(out var unitId) ? unitId : null);
            ShowFeedback(result.Warning);
        }
        finally { SetBusy(false); }
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args) => args.Cancel = _busy;

    private async void Import_Click(object sender, RoutedEventArgs args)
    {
        var previousFeedback = Feedback.Text;
        SetBusy(true);
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            var handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                ShowFeedback(previousFeedback);
                return;
            }
            var product = await _model.ImportMonitorProductAsync(file.Path);
            UpdateProducts([.. _products, product], product);
            ShowFeedback(UiText.Format("ModbusObservedImported", "Loaded {0}. Confirm the device ID and apply.", product.Definition.Name));
        }
        catch (Exception ex) { ShowFeedback(UiText.Format("ModbusObservedImportError", "Couldn't load JSON: {0}", ex.Message)); }
        finally { SetBusy(false); }
    }

    private void UpdateProducts(IReadOnlyList<ModbusDevicePreset> products, ModbusDevicePreset? selection = null)
    {
        _products = products.ToArray();
        ProductPicker.ItemsSource = _products;
        ProductPicker.SelectedItem = selection ?? _products.FirstOrDefault();
    }

    private void UpdateAssignments(int? selected)
    {
        var assignments = _model.GetMonitorProductRows().ToArray();
        AssignmentList.ItemsSource = assignments;
        AssignmentList.SelectedItem = assignments.FirstOrDefault(item => item.UnitId == selected);
        EmptyAssignments.Visibility = assignments.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AssignmentList.Visibility = assignments.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshActions();
    }

    private void Product_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (ProductPicker.SelectedItem is not ModbusDevicePreset product)
        {
            Preview.Visibility = Visibility.Collapsed;
            PointList.ItemsSource = null;
            RefreshActions();
            return;
        }
        var definition = product.Definition;
        if (UnitIdBox.Text.Length == 0 || (TryGetUnit(out var unit) && unit == _defaultUnit))
            UnitIdBox.Text = definition.UnitId.ToString(CultureInfo.InvariantCulture);
        _defaultUnit = definition.UnitId;
        SourceText.Text = definition.Source;
        SourceText.Visibility = definition.Source.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(SourceText, definition.Source);
        PointList.ItemsSource = definition.Points.OrderBy(point => point.Area).ThenBy(point => point.Address)
            .Select(point => $"FC{point.Area:00} · {ModbusObservedValues.RangeText(point.Address, point.Item().RegisterCount)} · {point.Name} · {point.ValueType} × {point.Scale} {point.Unit}".TrimEnd()).ToArray();
        Preview.Visibility = Visibility.Visible;
        RefreshActions();
    }

    private void Assignment_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (AssignmentList.SelectedItem is ModbusMonitorProductRow row)
        {
            var productId = _model.GetMonitorProducts()?.GetValueOrDefault(row.UnitId);
            ProductPicker.SelectedItem = _products.FirstOrDefault(product => product.Id == productId);
            UnitIdBox.Text = row.UnitId.ToString(CultureInfo.InvariantCulture);
        }
        RefreshActions();
    }

    private void Assign_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || !TryGetUnit(out var unitId) || ProductPicker.SelectedItem is not ModbusDevicePreset product) return;
        _model.AssignMonitorProduct(unitId, product);
        UpdateAssignments(unitId);
        ShowFeedback(UiText.Format("ModbusObservedAssigned", "Applied {0} to device ID {1}.", product.Definition.Name, unitId));
    }

    private void Remove_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || AssignmentList.SelectedItem is not ModbusMonitorProductRow row) return;
        _model.RemoveMonitorProduct(row.UnitId);
        UpdateAssignments(null);
        ShowFeedback(UiText.Format("ModbusObservedRemoved", "Removed the definition for device ID {0}.", row.UnitId));
    }

    private bool TryGetUnit(out int unitId) => int.TryParse(UnitIdBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out unitId) && unitId is >= 1 and <= 247;
    private void UnitId_Changed(object sender, TextChangedEventArgs args) => RefreshActions();

    private void SetBusy(bool value)
    {
        _busy = value;
        if (value) ShowFeedback(UiText.Get("ModbusObservedLoading", "Loading device definitions…"));
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (AssignmentList is null) return;
        UnitIdBox.IsEnabled = ProductPicker.IsEnabled = ImportButton.IsEnabled = AssignmentList.IsEnabled = !_busy;
        AssignButton.IsEnabled = !_busy && TryGetUnit(out _) && ProductPicker.SelectedItem is ModbusDevicePreset;
        RemoveButton.IsEnabled = !_busy && AssignmentList.SelectedItem is ModbusMonitorProductRow;
    }

    private void ShowFeedback(string message)
    {
        Feedback.Text = message;
        Feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

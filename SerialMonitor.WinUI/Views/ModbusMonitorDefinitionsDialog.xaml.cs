using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusMonitorDefinitionsDialog : ContentDialog
{
    private readonly ProtocolViewModel _model;
    private readonly ClipboardCopySession _copySession = new();
    private bool _busy;
    private string? _suggestedUnitId;
    private ModbusDevicePreset[] _products = [];

    public ModbusMonitorDefinitionsDialog(ProtocolViewModel model)
    {
        _model = model;
        InitializeComponent();
        Closed += (_, _) => _copySession.Cancel();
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

    internal Func<string, CancellationToken, Task> CopyTextAsync { get; set; } = ClipboardTextCopy.CopyAsync;
    internal Func<nint, Task<string?>> PickFileAsync { get; set; } = ModbusProductFilePicker.PickAsync;

    private void Guide_Opening(object sender, object args) => SetGuideFeedback(string.Empty);
    private void Guide_Closed(object sender, object args) => _copySession.Cancel();

    private async void CopyTable_Click(object sender, RoutedEventArgs args) =>
        await CopyAuthoringFileAsync("modbus_register_template.tsv",
            UiText.Get("ModbusObservedTableCopied", "Template copied. Paste into cell A1 in Excel."));

    private async void CopyExample_Click(object sender, RoutedEventArgs args) =>
        await CopyAuthoringFileAsync("modbus_sensor_example.json",
            UiText.Get("ModbusObservedExampleCopied", "Example copied. Edit it and save it as a .json file."));

    private async void CopyGuide_Click(object sender, RoutedEventArgs args) =>
        await CopyAuthoringFileAsync("modbus_sensor_authoring.md",
            UiText.Get("ModbusObservedGuideCopied", "Instructions copied. Paste them in your AI chat and attach the manual."));

    private async Task CopyAuthoringFileAsync(string file, string success)
    {
        using var request = _copySession.TryBegin(file);
        if (request is null) return;
        SetGuideFeedback(UiText.Get("ModbusObservedCopying", "Copying…"));
        try
        {
            var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "docs", file), request.Token);
            await CopyTextAsync(text, request.Token);
            if (_copySession.IsCurrent(request)) SetGuideFeedback(success);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_copySession.IsCurrent(request))
                SetGuideFeedback(UiText.Format("ModbusObservedCopyError", "Couldn't copy. Try again. {0}", ex.Message));
        }
        finally { _copySession.Complete(request); }
    }

    private void SetGuideFeedback(string message)
    {
        GuideFeedback.Text = message;
        GuideFeedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal Func<Task<string>> ReadClipboardAsync { get; set; } = async () =>
    {
        var content = Clipboard.GetContent();
        return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : "";
    };

    private async void Paste_Click(object sender, RoutedEventArgs args) => await ImportAsync(paste: true);
    private async void Import_Click(object sender, RoutedEventArgs args) => await ImportAsync(paste: false);

    private async Task ImportAsync(bool paste)
    {
        if (_busy) return;
        var previousFeedback = Feedback.Text;
        SetBusy(true);
        try
        {
            ModbusDevicePreset product;
            if (paste)
            {
                var text = await ReadClipboardAsync();
                if (string.IsNullOrWhiteSpace(text)) { ShowFeedback(UiText.Get("ModbusObservedPasteEmpty", "Copy the product JSON first.")); return; }
                product = await _model.PasteMonitorProductAsync(text);
            }
            else
            {
                var handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var path = await PickFileAsync(handle);
                if (path is null) { ShowFeedback(previousFeedback); return; }
                product = await _model.ImportMonitorProductAsync(path);
            }
            UpdateProducts([.. _products, product], product);
            Preview.IsExpanded = true;
            ShowFeedback(UiText.Get("ModbusObservedImported", "Check the packet's ID, then link the product."));
        }
        catch (Exception ex) { ShowFeedback(UiText.Format("ModbusObservedImportError", "Couldn't import the product. {0}", ex.Message)); }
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
        AssignmentsPanel.Visibility = assignments.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (UnitIdBox.Text.Length == 0 || UnitIdBox.Text == _suggestedUnitId)
        {
            _suggestedUnitId = definition.UnitId.ToString(CultureInfo.InvariantCulture);
            UnitIdBox.Text = _suggestedUnitId;
        }
        ProductSource.Text = definition.Source;
        ProductSource.Visibility = definition.Source.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(ProductSource, definition.Source.Length > 0 ? definition.Source : null);
        var swapBytes = UiText.Get("ModbusValuesSwapBytes", "Swap bytes");
        var swapWords = UiText.Get("ModbusValuesSwapWords", "Swap words");
        PointList.ItemsSource = definition.Points.OrderBy(point => point.Area).ThenBy(point => point.Address)
            .Select(point => $"FC{point.Area:00} · {ModbusObservedValues.RangeText(point.Address, point.Item().RegisterCount)} · {point.Name} · {point.ValueType} × {point.Scale} {point.Unit}".TrimEnd()
                + (point.SwapBytes ? " · " + swapBytes : "") + (point.SwapWords ? " · " + swapWords : "")
                + (point.BitFields is { } fields ? " · " + ModbusObservedValues.FormatBits(fields) : "")).ToArray();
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
            _suggestedUnitId = null;
        }
        RefreshActions();
    }

    private void Assign_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || !TryGetUnit(out var unitId) || ProductPicker.SelectedItem is not ModbusDevicePreset product) return;
        _model.AssignMonitorProduct(unitId, product);
        UpdateAssignments(unitId);
        ShowFeedback(string.Empty);
    }

    private void Remove_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || AssignmentList.SelectedItem is not ModbusMonitorProductRow row) return;
        _model.RemoveMonitorProduct(row.UnitId);
        UpdateAssignments(null);
        ShowFeedback(string.Empty);
    }

    private bool TryGetUnit(out int unitId) => int.TryParse(UnitIdBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out unitId) && unitId is >= 1 and <= 247;
    private void UnitId_Changed(object sender, TextChangedEventArgs args)
    {
        if (UnitIdBox.Text != _suggestedUnitId) _suggestedUnitId = null;
        RefreshActions();
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        if (value) ShowFeedback(UiText.Get("ModbusObservedLoading", "Loading device definitions…"));
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (AssignmentList is null) return;
        UnitIdBox.IsEnabled = ProductPicker.IsEnabled = ImportButton.IsEnabled = PasteButton.IsEnabled = GuideButton.IsEnabled = AssignmentList.IsEnabled = !_busy;
        AssignButton.IsEnabled = !_busy && TryGetUnit(out _) && ProductPicker.SelectedItem is ModbusDevicePreset;
        RemoveButton.IsEnabled = !_busy && AssignmentList.SelectedItem is ModbusMonitorProductRow;
    }

    private void ShowFeedback(string message)
    {
        Feedback.Text = message;
        Feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

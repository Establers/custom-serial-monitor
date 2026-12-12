using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ModbusPollingEditorDialog : ContentDialog
{
    private bool _restoreQueued, _restoringSelection;
    private int _selectionGeneration;
    private CancellationTokenSource? _productLoad;
    private IReadOnlyList<ModbusPollingGroup> _ranges = [];
    internal IModbusDeviceLibrary ProductLibrary { get; set; } = ModbusDeviceLibrary.CreateDefault();
    public ModbusPollingEditorViewModel Model { get; }
    public ModbusPollingSettings ResultSettings { get; private set; } = new();
    public ModbusMonitorSettings? ItemEditorSettings { get; private set; }

    public ModbusPollingEditorDialog(ModbusPollingSettings settings)
    {
        Model = new(settings);
        InitializeComponent();
        DataContext = Model;
    }

    public void ClearItemEditorRequest() => ItemEditorSettings = null;
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("CommandSpace") is FrameworkElement commandSpace)
            commandSpace.Margin = EditorPanel.Margin;
    }

    private void GroupSelection_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_restoringSelection || _restoreQueued || !IsLoaded) return;
        _restoreQueued = true;
        var generation = _selectionGeneration;
        // A TwoWay setter can reject invalid navigation before WinUI finishes
        // selecting the row. Reconcile only the visible selection afterward.
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (generation != _selectionGeneration) return;
            _restoreQueued = false;
            if (!IsLoaded) return;
            _restoringSelection = true;
            try
            {
                if (!ReferenceEquals(GroupList.SelectedItem, Model.SelectedGroup))
                    GroupList.SelectedItem = Model.SelectedGroup;
            }
            finally { _restoringSelection = false; }
        })) _restoreQueued = false;
    }

    private void Dialog_Unloaded(object sender, RoutedEventArgs args)
    {
        _productLoad?.Cancel();
        _selectionGeneration++;
        _restoreQueued = false;
    }

    private async void ProductFlyout_Opening(object sender, object args)
    {
        _productLoad?.Cancel();
        using var loading = _productLoad = new();
        ProductPanel.DataContext = Model;
        ProductPicker.ItemsSource = null;
        ProductPicker.IsEnabled = ProductUnit.IsEnabled = AddProductGroupsButton.IsEnabled = false;
        IncludeGroups.IsChecked = false;
        RangePreview.Text = UiText.Get("ModbusObservedLoading", "Loading device definitions…");
        try
        {
            var catalog = await ProductLibrary.LoadAsync(loading.Token);
            if (loading.IsCancellationRequested) return;
            if (catalog.Items.Count == 0)
            {
                RangePreview.Text = UiText.Get("ModbusNoProducts", "Import a product in Device definitions first.") + " " + catalog.Warning;
                return;
            }
            ProductPicker.IsEnabled = ProductUnit.IsEnabled = true;
            ProductPicker.ItemsSource = catalog.Items;
            ProductPicker.SelectedIndex = 0;
            if (catalog.Warning.Length > 0) RangePreview.Text += "\n" + catalog.Warning;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception ex) { if (!loading.IsCancellationRequested) RangePreview.Text = ex.Message; }
        finally { if (ReferenceEquals(_productLoad, loading)) _productLoad = null; }
    }

    private void ProductFlyout_Closed(object sender, object args) => _productLoad?.Cancel();

    private void Product_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (ProductPicker.SelectedItem is not ModbusDevicePreset product)
        {
            _ranges = [];
            AddProductGroupsButton.IsEnabled = false;
            return;
        }
        ProductUnit.Text = product.Definition.UnitId.ToString();
        PreviewProduct();
    }

    private void ProductUnit_Changed(object sender, TextChangedEventArgs args) => PreviewProduct();

    private void PreviewProduct()
    {
        if (ProductPicker?.SelectedItem is not ModbusDevicePreset product) return;
        AddProductGroupsButton.IsEnabled = false;
        _ranges = [];
        try
        {
            int.TryParse(ProductUnit.Text, out var unit);
            _ranges = ModbusProductGroups.Create(product.Definition, unit);
            RangePreview.Text = string.Join("\n", _ranges.Select(group => group.Settings)
                .Select(s => $"ID {s.UnitId} · FC{s.Function:00} · {ModbusObservedValues.RangeText(s.Address, s.Quantity)} ({s.Quantity})"));
            AddProductGroupsButton.IsEnabled = _ranges.Count > 0;
        }
        catch (ArgumentException ex) { RangePreview.Text = ex.Message; }
    }

    private void AddProductGroups_Click(object sender, RoutedEventArgs args)
    {
        // The final TextChanged event may still be queued when the button is invoked.
        PreviewProduct();
        if (_ranges.Count == 0) return;
        if (!Model.AddProductGroups(_ranges, IncludeGroups.IsChecked == true)) { RangePreview.Text = Model.Error; return; }
        ProductFlyout.Hide();
        GroupList.ScrollIntoView(Model.SelectedGroup);
    }

    private void New_Click(object sender, RoutedEventArgs args) => Model.NewGroup();
    private void Duplicate_Click(object sender, RoutedEventArgs args) => Model.DuplicateGroup();
    private void SaveGroup_Click(object sender, RoutedEventArgs args) => Model.SaveGroup();
    private void Remove_Click(object sender, RoutedEventArgs args) => Model.RemoveGroup();
    private void Clear_Click(object sender, RoutedEventArgs args) => Model.ClearGroups();
    private void Items_Click(object sender, RoutedEventArgs args)
    {
        if (Model.CreateItemEditorSettings() is not { } settings) return;
        ItemEditorSettings = settings;
        // The caller opens the item editor only after this dialog has closed.
        // WinUI permits one ContentDialog per XamlRoot at a time.
        Hide();
    }
    private void Apply_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!Model.TryApply(out var settings)) { args.Cancel = true; return; }
        ResultSettings = settings;
    }
}

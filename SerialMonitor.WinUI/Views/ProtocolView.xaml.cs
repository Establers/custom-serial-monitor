using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class ProtocolView : UserControl
{
    private DispatcherQueueTimer? _timer;
    private long? _tabVisibilityToken;
    private TabView? _tabs;
    private TabViewItem? _tab;
    private bool _isNarrow;
    private ProtocolViewModel? _attachedModel;
    private bool _latestScrollQueued;
    private int _viewGeneration;
    private ProtocolViewModel? Model => DataContext as ProtocolViewModel;
    public ProtocolView()
    {
        // Subscribe before the element joins the tree. Registering Loaded
        // inside InitializeComponent during Loading can miss the first visit.
        Loaded += View_Loaded;
        Unloaded += View_Unloaded;
        Loading += OnFirstLoading;
    }

    private void OnFirstLoading(FrameworkElement sender, object args)
    {
        Loading -= OnFirstLoading;
        InitializeComponent();
        PacketList.AddHandler(PointerPressedEvent, new PointerEventHandler(PacketList_PointerPressed), true);
        PacketList.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(PacketList_PointerWheelChanged), true);
        PacketList.AddHandler(KeyDownEvent, new KeyEventHandler(PacketList_KeyDown), true);
    }

    private void View_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Side docks need a second toolbar row so the selector, packet actions
        // and shared Stop remain reachable at the minimum panel width.
        var compactToolbar = args.NewSize.Width < 720;
        ProtocolToolbar.ColumnDefinitions[0].Width = compactToolbar
            ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        PresentationSelector.Width = compactToolbar ? double.NaN : 270;
        ProtocolToolbar.ColumnDefinitions[1].Width = compactToolbar
            ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ProtocolToolbar.ColumnDefinitions[2].Width = compactToolbar ? new GridLength(0) : GridLength.Auto;
        ProtocolToolbar.RowSpacing = compactToolbar ? 4 : 0;
        ProtocolWorkspaceHeader.Visibility = compactToolbar ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(ProtocolToolbarActions, compactToolbar ? 1 : 0);
        Grid.SetColumn(ProtocolToolbarActions, compactToolbar ? 0 : 2);
        // Less frequent packet actions remain available in the overflow.
        var overflow = args.NewSize.Width < 1030;
        PacketBuilderSlot.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        DeviceDefinitionsSlot.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        PacketUtilityActions.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
        PacketOverflowButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        var compactRequests = args.NewSize.Width < 780;
        RequestFilterButton.MaxWidth = Math.Max(50, args.NewSize.Width - 205);
        RequestCompactHeader.Visibility = compactRequests ? Visibility.Visible : Visibility.Collapsed;
        RequestWideHeader.Visibility = compactRequests ? Visibility.Collapsed : Visibility.Visible;
        RequestList.ItemTemplate = (DataTemplate)Resources[compactRequests ? "RequestCompactRow" : "RequestWideRow"];
        // Stacking needs enough vertical space for two headers and scrollable
        // content. Keep the split layout in short Inspectors, even when narrow.
        var narrow = args.NewSize.Width < 780 && args.NewSize.Height >= 280;
        if (narrow == _isNarrow) return;
        _isNarrow = narrow;
        // Keep both panes scrollable inside the available Inspector height.
        // A fixed minimum here pushes the footer and details out of small panels.
        PacketWorkspace.ColumnDefinitions[0].Width = new GridLength(narrow ? 1 : 3, GridUnitType.Star);
        PacketWorkspace.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        PacketWorkspace.RowDefinitions[0].Height = new GridLength(narrow ? 2 : 1, GridUnitType.Star);
        PacketWorkspace.RowDefinitions[1].Height = narrow ? new GridLength(3, GridUnitType.Star) : new GridLength(0);
        DetailsPanel.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
        Grid.SetColumn(DetailsPanel, narrow ? 0 : 1);
        Grid.SetRow(DetailsPanel, narrow ? 1 : 0);
    }

    private void Statistics_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        TrafficCount.Visibility = width >= 148 ? Visibility.Visible : Visibility.Collapsed;
        TrafficDivider.Visibility = CrcErrors.Visibility = width >= 240 ? Visibility.Visible : Visibility.Collapsed;
        CrcCount.Visibility = width >= 340 ? Visibility.Visible : Visibility.Collapsed;
        OtherStatistics.Visibility = width >= 530 ? Visibility.Visible : Visibility.Collapsed;
        StatisticsMetadata.Visibility = width >= 715 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PacketMode_Checked(object sender, RoutedEventArgs args)
    {
        var requests = ReferenceEquals(sender, RequestsButton);
        if (Model is not { } model || requests == model.IsRequestSummary) return;
        model.ShowRequests(requests);
        if (model.IsPacketList) ScrollToSelection();
    }

    // RadioButton changes the sibling's local IsChecked value on selection. Keep
    // both buttons in sync when a drill-down or role switch changes the view.
    private void Model_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ProtocolViewModel.IsRequestSummary)) SyncPacketMode();
    }

    private void SyncPacketMode()
    {
        if (Model is not { } model) return;
        PacketsButton.IsChecked = model.IsPacketList;
        RequestsButton.IsChecked = model.IsRequestSummary;
    }

    private void RequestList_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not ModbusRequestRow row || Model is not { } model) return;
        model.OpenRequest(row);
        ScrollToSelection();
    }

    private void RequestFilter_Click(object sender, RoutedEventArgs args)
    {
        Model?.ClearRequestFilter();
        ScrollToSelection();
    }

    private void ScrollToSelection()
    {
        var generation = _viewGeneration;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (generation == _viewGeneration && IsLoaded &&
                Model is { IsVisible: true, IsPacketList: true, SelectedFrame: { } selected } model &&
                (!model.IsFollowingLatest || model.IsDisplayPaused))
                PacketList.ScrollIntoView(selected);
        });
    }

    private async void Setup_Click(object sender, RoutedEventArgs args)
    {
        SetupMenu.Hide();
        await MonitorView.TransferSetupAsync(ReferenceEquals(sender, ImportSetup));
    }

    private void View_Loaded(object sender, RoutedEventArgs args)
    {
        _viewGeneration++;
        _latestScrollQueued = false;
        DetachModel();
        _attachedModel = Model;
        if (_attachedModel is not null)
        {
            _attachedModel.LatestRequested += Model_LatestRequested;
            _attachedModel.PropertyChanged += Model_PropertyChanged;
            SyncPacketMode();
        }
        DependencyObject? parent = this;
        while ((parent = VisualTreeHelper.GetParent(parent)) is not null)
        {
            if (parent is TabViewItem tab) _tab = tab;
            if (parent is TabView tabs) { _tabs = tabs; break; }
        }
        _tab ??= _tabs?.TabItems.OfType<TabViewItem>().FirstOrDefault(item => ReferenceEquals(item.Content, this));
        if (_tabs is not null)
        {
            _tabs.SelectionChanged -= Tabs_SelectionChanged;
            _tabs.SelectionChanged += Tabs_SelectionChanged;
        }
        if (_tabs is not null)
            _tabVisibilityToken = _tabs.RegisterPropertyChangedCallback(VisibilityProperty, Tabs_VisibilityChanged);
        _timer ??= DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick -= Timer_Tick;
        _timer.Tick += Timer_Tick;
        UpdateVisibility();
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateVisibility();
    private void Tabs_VisibilityChanged(DependencyObject sender, DependencyProperty property) => UpdateVisibility();

    private bool _pageActive = true;

    internal void SetPageActive(bool active)
    {
        _pageActive = active;
        if (_attachedModel is not null) UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        // A detached view has no parent tab. It must stay idle.
        if (!IsLoaded) return;
        var visible = _pageActive &&
                      (_tabs is null || (_tabs.Visibility == Visibility.Visible && ReferenceEquals(_tabs.SelectedItem, _tab)));
        if (Model is { } model)
        {
            var restoreSelection = visible && !model.IsVisible;
            model.IsVisible = visible;
            if (restoreSelection) RefreshRole(model);
            if (restoreSelection && model.SelectedFrame is not null) ScrollToSelection();
        }
        if (!visible) _timer?.Stop();
        else if (_timer is { IsRunning: false }) _timer.Start();
    }

    private void Timer_Tick(DispatcherQueueTimer sender, object args) =>
        RuntimeDiagnostics.RunTimerTick(this, static owner => owner.RefreshVisibleProtocol());

    private void RefreshVisibleProtocol()
    {
        if (!IsLoaded || !_pageActive || Model is not { IsVisible: true } model) return;
        if (!RefreshRole(model) && model.SelectedProtocolIndex != 0) model.Refresh();
    }

    private static bool RefreshRole(ProtocolViewModel model)
    {
        if (model.IsRegisterMonitorSelected) model.Modbus?.Refresh();
        else if (model.IsSensorSelected) model.Sensor?.Refresh();
        else return false;
        return true;
    }

    private void Pin_Click(object sender, RoutedEventArgs args) => Model?.ToggleReference();
    private void OnlyCrc_Click(object sender, RoutedEventArgs args)
    {
        if (Model is not { } model) return;
        model.FilterCrcErrors();
        if (model.FilterValidationError.Length == 0) FilterFlyout.Hide();
    }

    private async void Inspect_Click(object sender, RoutedEventArgs args)
    {
        if (Model is not { SelectedFrame: not null } model) return;
        try { await new PacketInsightsDialog(model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme }.ShowAsync(); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Protocol.Inspect", ex);
            model.ReportInspectionError(ex.Message);
        }
    }
    private void Clear_Click(object sender, RoutedEventArgs args) => Model?.Clear();
    private void ResetStatistics_Click(object sender, RoutedEventArgs args) => Model?.ResetStatistics();

    private void PacketActionsFlyout_Opening(object sender, object args) => PacketActionsPanel.DataContext = Model;
    private void BuildPacketFromOverflow_Click(object sender, RoutedEventArgs args)
    {
        PacketActionsFlyout.Hide();
        BuildPacket_Click(sender, args);
    }

    private async void BuildPacket_Click(object sender, RoutedEventArgs args)
    {
        if (Model?.SelectedProtocolIndex != 1) return;
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var dialog = new ModbusPacketBuilderDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Protocol.PacketBuilder", ex);
            if (Model is { } model) model.ReportPacketBuilderError();
        }
        finally { button.IsEnabled = true; }
    }

    private void DeviceDefinitionsFromOverflow_Click(object sender, RoutedEventArgs args)
    {
        PacketActionsFlyout.Hide();
        DeviceDefinitions_Click(sender, args);
    }

    private async void DeviceDefinitions_Click(object sender, RoutedEventArgs args)
    {
        if (Model is not { SelectedViewIndex: 1 } model) return;
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            var dialog = new ModbusMonitorDefinitionsDialog(model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Protocol.DeviceDefinitions", ex);
            model.ReportDeviceDefinitionsError();
        }
        finally { button.IsEnabled = true; }
    }

    private async void Review_Click(object sender, RoutedEventArgs args)
    {
        if (Model is not { DeviceValues.Count: > 0 } model) return;
        ReviewButton.IsEnabled = false;
        try { await new ModbusReadReviewDialog(model) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme }.ShowAsync(); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Protocol.ReadReview", ex);
            model.ReportDeviceDefinitionsError();
        }
        finally { ReviewButton.IsEnabled = true; }
    }

    private void Model_LatestRequested(object? sender, EventArgs args)
    {
        if (_latestScrollQueued) return;
        _latestScrollQueued = true;
        var generation = _viewGeneration;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (generation != _viewGeneration) return;
            _latestScrollQueued = false;
            if (Model is { IsVisible: true, IsFollowingLatest: true, IsDisplayPaused: false } model && model.Frames.Count > 0)
                PacketList.ScrollIntoView(model.Frames[^1]);
        })) _latestScrollQueued = false;
    }

    private void PacketList_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (Model is { } model) model.IsFollowingLatest = false;
    }

    private void PacketList_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (args.GetCurrentPoint(PacketList).Properties.MouseWheelDelta > 0 && Model is { } model)
            model.IsFollowingLatest = false;
    }

    private void PacketList_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (AppShortcuts.Matches(AppShortcutAction.TextNavigation, args.Key) && Model is { } model)
            model.IsFollowingLatest = false;
    }

    private void FilterFlyout_Opening(object sender, object args)
    {
        FilterEditorPanel.DataContext = Model;
        Model?.BeginFilterEdit();
    }

    private void ApplyFilters_Click(object sender, RoutedEventArgs args) => ApplyFilters();
    private void ApplyFilters()
    {
        if (Model?.TryApplyFilters() == true) FilterFlyout.Hide();
    }
    private void ResetFilters_Click(object sender, RoutedEventArgs args)
    {
        Model?.ResetFilters();
        FilterFlyout.Hide();
    }
    private void FilterInput_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!AppShortcuts.Matches(AppShortcutAction.EditorConfirm, args.Key)) return;
        args.Handled = true;
        ApplyFilters();
    }

    private void DetachModel()
    {
        if (_attachedModel is null) return;
        _attachedModel.LatestRequested -= Model_LatestRequested;
        _attachedModel.PropertyChanged -= Model_PropertyChanged;
        _attachedModel = null;
    }

    private void View_Unloaded(object sender, RoutedEventArgs args)
    {
        _viewGeneration++;
        _latestScrollQueued = false;
        DetachModel();
        if (_tabs is not null) _tabs.SelectionChanged -= Tabs_SelectionChanged;
        if (_tabVisibilityToken is long token) _tabs?.UnregisterPropertyChangedCallback(VisibilityProperty, token);
        _tabVisibilityToken = null;
        if (_timer is not null) { _timer.Stop(); _timer.Tick -= Timer_Tick; }
        if (Model is { } model) model.IsVisible = false;
        _tabs = null;
        _tab = null;
    }
}

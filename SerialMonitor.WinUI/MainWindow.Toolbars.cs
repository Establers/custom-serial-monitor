using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private void MainToolbar_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeToolbar();

    private void ArrangeToolbar()
    {
        if (_viewModel is null || MainToolbar.ActualWidth <= 0) return;
        var width = MainToolbar.ActualWidth;
        // In HEX mode reserve space for the grouping timeout and RX bus statistics.
        var hex = _viewModel.IsHexRxViewSelected;
        var stacked = width < (hex ? 1120 : 760);
        Grid.SetColumnSpan(ConnectionBar, stacked ? 2 : 1);
        Grid.SetColumn(LogActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(LogActions, stacked ? 2 : 1);
        Grid.SetRow(LogActions, stacked ? 1 : 0);
        LogActions.Margin = stacked ? new Thickness(0, 4, 0, 0) : default;
        LogActionDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;

        var captions = stacked || width >= (hex ? 1280 : 900);
        PortLabel.Visibility = BaudLabel.Visibility = SearchLauncherLabel.Visibility = FilterLabel.Visibility =
            captions ? Visibility.Visible : Visibility.Collapsed;
        VisibleLogFilterButton.Width = captions ? 96 : 64;
        ExportLabel.Visibility = width >= 1050 && !hex
            ? Visibility.Visible : Visibility.Collapsed;
        // Port, speed and connection state already appear in the selectors, tab and Connect button.
        // Preserve the text for unavailable ports, conflicts, faults and reconnect attempts.
        var details = width >= 1160 && !hex ||
                      _viewModel.IsAutoReconnectRunning || _viewModel.IsSerialConnectionFaulted ||
                      (!_viewModel.IsConnected && !string.IsNullOrEmpty(_viewModel.SelectedActualPortName)
                       && !_viewModel.CanConnect);
        ConnectionStateTextBlock.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        UpdateToolbarScrollButtons(ConnectionToolbarScrollViewer);
    }

    private void CommandsPanel_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        if (width <= 0 || IsClosingOrClosed) return;
        // Use the actual terminal column. The inspector can be docked on either side.
        var stacked = width < 760;
        Grid.SetColumnSpan(CommandBar, stacked ? 3 : 1);
        Grid.SetRow(QuickBar, stacked ? 1 : 0);
        Grid.SetColumn(QuickBar, stacked ? 0 : 1);
        Grid.SetColumnSpan(QuickBar, stacked ? 2 : 1);
        QuickBar.Margin = stacked ? new Thickness(0, 4, 0, 0) : new Thickness(12, 0, 0, 0);
        QuickBar.MaxWidth = stacked ? double.PositiveInfinity : Math.Min(width * 0.46, width - 452);
        Grid.SetRow(InspectorActions, stacked ? 1 : 0);
        InspectorActions.Margin = stacked ? new Thickness(0, 4, 0, 0) : default;
        InspectorActionLabel.Visibility = width < 460 ? Visibility.Collapsed : Visibility.Visible;
        ApplyInspectorLayout();
    }

    private void EventSummary_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0) return;
        var stacked = args.NewSize.Width < 670;
        Grid.SetRow(EventSummaryStatus, stacked ? 1 : 0);
        Grid.SetColumn(EventSummaryStatus, stacked ? 0 : 1);
        Grid.SetColumnSpan(EventSummaryStatus, stacked ? 4 : 1);
        ((Grid)sender).RowSpacing = stacked ? 3 : 0;
    }

    private void ToggleInspector_Click(object sender, RoutedEventArgs args) => ToggleInspectorCollapsed();

    private void UpdateInspectorAction()
    {
        var label = _isInspectorCollapsed
            ? UiText.Get("ShowToolPanel", "Show panel")
            : UiText.Get("HideToolPanel", "Hide panel");
        InspectorActionIcon.Glyph = _inspectorDockPosition switch
        {
            InspectorDockPosition.Left => _isInspectorCollapsed ? "\uE76C" : "\uE76B",
            InspectorDockPosition.Right => _isInspectorCollapsed ? "\uE76B" : "\uE76C",
            _ => _isInspectorCollapsed ? "\uE70E" : "\uE70D"
        };
        if (InspectorActionLabel.Text == label) return;
        InspectorActionLabel.Text = label;
        AutomationProperties.SetName(ToggleInspectorButton, label);
        AppToolTipService.SetToolTip(ToggleInspectorButton, label);
    }

    private void OpenSearch_Click(object sender, RoutedEventArgs args) => FocusSearchBox("toolbar");

    private void ShowLogSearch()
    {
        if (SearchBar.Visibility == Visibility.Visible) return;
        SearchBar.Visibility = Visibility.Visible;
        if (_isInspectorResizeDragging) return;
        QueueXtermFit();
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs args) => HideLogSearch();

    private void SearchBar_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !AppShortcuts.Matches(AppShortcutAction.SearchCancel, args.Key)) return;
        args.Handled = true;
        _viewModel.RecordSearchEscapeShortcut("search box");
        HideLogSearch();
    }

    private void HideLogSearch()
    {
        SearchBar.Visibility = Visibility.Collapsed;
        XtermLogWebView.Focus(FocusState.Programmatic);
        QueueXtermFit();
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private void MainToolbar_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeToolbar();

    private void FooterText_SizeChanged(object sender, SizeChangedEventArgs args) =>
        UpdateToolbarScrollButtons(FooterScrollViewer);

    private void ArrangeToolbar()
    {
        if (_viewModel is null || MainToolbar.ActualWidth <= 0) return;
        var width = MainToolbar.ActualWidth;
        // Keep the log actions reachable next to the connection state, port and speed.
        // HEX also needs room for the grouping timeout and RX bus statistics.
        var hex = _viewModel.IsHexRxViewSelected;
        var stacked = width < (hex ? 940 : 560);
        var tight = _splitMode && width < 235;
        // Six 24-DIP actions and the narrow filter fit beside one another.
        var compactSplit = _splitMode && stacked &&
            (width < 196 || Root.ActualHeight < TabWorkspace<IConnectionTab>.MinimumPaneHeight);
        LogActions.Spacing = tight ? 0 : 2;
        LogActions.Visibility = compactSplit ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(ConnectionBar, stacked ? 2 : 1);
        Grid.SetColumn(LogActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(LogActions, stacked ? 2 : 1);
        Grid.SetRow(LogActions, stacked ? 1 : 0);
        LogActions.Margin = stacked ? new Thickness(0, 2, 0, 0) : default;
        LogActionDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;

        VisibleLogFilterButton.Width = tight ? 48 : width < (hex ? 995 : 645) ? 64 : 96;
        TabConnectionAction.IsEnabled = _viewModel.CanToggleConnection || _viewModel.CanEditConnectionSettings;
        var retrying = _viewModel.IsAutoReconnectRunning;
        ConnectionSettingsButton.IsEnabled = !retrying && (_viewModel.CanEditConnectionSettings || _viewModel.IsConnected);
        ConnectIcon.Visibility = !retrying && !_viewModel.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        DisconnectIcon.Visibility = !retrying && _viewModel.IsConnected ? Visibility.Visible : Visibility.Collapsed;
        ConnectedIndicator.Visibility = DisconnectIcon.Visibility;
        CancelReconnectIcon.Visibility = retrying ? Visibility.Visible : Visibility.Collapsed;
        ModeStatus.Visibility = hex || width < 340 || (!stacked && width < 600) ? Visibility.Collapsed : Visibility.Visible;
        ConnectionStateTextBlock.Text = string.IsNullOrWhiteSpace(_viewModel.SelectedPort)
            ? UiText.Get("TabChoosePort", "Choose a port") : _viewModel.ConnectionStateText;
        UpdateToolbarScrollButtons(ConnectionToolbarScrollViewer);
    }

    private async void ConnectionSettingsButton_Click(object sender, RoutedEventArgs args) =>
        await ShowTabSettingsAsync();

    private void ConnectionText_SizeChanged(object sender, SizeChangedEventArgs args) =>
        UpdateToolbarScrollButtons(ConnectionToolbarScrollViewer);

    private void CommandsPanel_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeCommands(args.NewSize.Width);

    private void ArrangeCommands(double width)
    {
        if (width <= 0 || IsClosingOrClosed) return;
        // Use the actual terminal column. The inspector can be docked on either side.
        var stacked = _splitMode || width < 520;
        TxFields.MinWidth = _splitMode ? 184 : 160;
        Grid.SetColumnSpan(CommandBar, stacked ? 2 : 1);
        Grid.SetRow(QuickBar, stacked ? 1 : 0);
        Grid.SetColumn(QuickBar, stacked ? 0 : 1);
        Grid.SetColumnSpan(QuickBar, stacked ? 2 : 1);
        QuickBar.Margin = stacked ? new Thickness(0, 2, 0, 0) : new Thickness(8, 0, 0, 0);
        QuickBar.MaxWidth = stacked ? double.PositiveInfinity : Math.Min(width * 0.5, width - 260);
        ApplyInspectorLayout();
    }

    private void EventSummary_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0) return;
        var stacked = args.NewSize.Width < 470;
        Grid.SetRow(EventSummaryStatus, stacked ? 1 : 0);
        Grid.SetColumn(EventSummaryStatus, stacked ? 0 : 1);
        Grid.SetColumnSpan(EventSummaryStatus, stacked ? 3 : 1);
        ((Grid)sender).RowSpacing = stacked ? 3 : 0;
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

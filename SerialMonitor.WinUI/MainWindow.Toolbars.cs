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
        // In HEX mode reserve space for the grouping timeout and RX bus statistics.
        var hex = _viewModel.IsHexRxViewSelected;
        var stacked = width < (hex ? 965 : 625);
        var compactSplit = _splitMode && stacked &&
            (width < 235 || Root.ActualHeight < TabWorkspace<IConnectionTab>.MinimumPaneHeight);
        LogActions.Visibility = compactSplit ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(ConnectionBar, stacked ? 2 : 1);
        Grid.SetColumn(LogActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(LogActions, stacked ? 2 : 1);
        Grid.SetRow(LogActions, stacked ? 1 : 0);
        LogActions.Margin = stacked ? new Thickness(0, 2, 0, 0) : default;
        LogActionDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;

        // Keep the full port and baud rate (including 1,000,000 bps) ahead of optional captions.
        var captions = stacked ? width >= 340 : width >= (hex ? 1100 : 820);
        SearchLauncherLabel.Visibility = FilterLabel.Visibility =
            captions ? Visibility.Visible : Visibility.Collapsed;
        VisibleLogFilterButton.Width = captions ? 96 : 64;
        ExportLabel.Visibility = width >= (hex ? 1230 : 945) ? Visibility.Visible : Visibility.Collapsed;
        TabConnectionAction.IsEnabled = _viewModel.CanToggleConnection || _viewModel.CanEditConnectionSettings;
        ModeStatus.Visibility = hex || width < 480 || (!stacked && width < 725) ? Visibility.Collapsed : Visibility.Visible;
        var iconOnly = width < 395;
        FileLoggingToggleTextBlock.Visibility = iconOnly ? Visibility.Collapsed : Visibility.Visible;
        FileLoggingIcon.Visibility = iconOnly ? Visibility.Visible : Visibility.Collapsed;
        ConnectionStateTextBlock.MaxWidth = 300;
        UpdateToolbarScrollButtons(ConnectionToolbarScrollViewer);
    }

    private void CommandsPanel_SizeChanged(object sender, SizeChangedEventArgs args) => ArrangeCommands(args.NewSize.Width);

    private void ArrangeCommands(double width)
    {
        if (width <= 0 || IsClosingOrClosed) return;
        // Use the actual terminal column. The inspector can be docked on either side.
        var stacked = _splitMode || width < 680;
        var narrow = width < 350;
        EndingLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        TxEndingSelector.Width = narrow ? 64 : 78;
        TxFields.MinWidth = narrow ? 256 : 306;
        Grid.SetColumnSpan(CommandBar, stacked ? 2 : 1);
        Grid.SetRow(QuickBar, stacked ? 1 : 0);
        Grid.SetColumn(QuickBar, stacked ? 0 : 1);
        Grid.SetColumnSpan(QuickBar, stacked ? 2 : 1);
        QuickBar.Margin = stacked ? new Thickness(0, 2, 0, 0) : new Thickness(8, 0, 0, 0);
        QuickBar.MaxWidth = stacked ? double.PositiveInfinity : Math.Min(width * 0.5, width - 372);
        ApplyInspectorLayout();
    }

    private void EventSummary_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0) return;
        var stacked = args.NewSize.Width < 570;
        Grid.SetRow(EventSummaryStatus, stacked ? 1 : 0);
        Grid.SetColumn(EventSummaryStatus, stacked ? 0 : 1);
        Grid.SetColumnSpan(EventSummaryStatus, stacked ? 4 : 1);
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

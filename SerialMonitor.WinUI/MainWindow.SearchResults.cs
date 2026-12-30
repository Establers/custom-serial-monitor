using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private void SearchResultsListView_Loaded(object sender, RoutedEventArgs args) => QueueSearchResultScroll();

    private void QueueSearchResultScroll()
    {
        if (IsClosingOrClosed || _searchResultScrollQueued || !SearchResultsListView.IsLoaded ||
            _viewModel.SelectedSearchResult is null) return;

        // The item collection and selection settle before scrolling. A direct
        // jump and its selection notification can arrive in the same turn.
        _searchResultScrollQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _searchResultScrollQueued = false;
            if (IsClosingOrClosed || !SearchResultsListView.IsLoaded ||
                _viewModel.SelectedSearchResult is not { } selected) return;
            try
            {
                var list = SearchResultsListView;
                if (list.ItemsPanelRoot is ItemsStackPanel panel &&
                    list.SelectedIndex > panel.FirstVisibleIndex && list.SelectedIndex < panel.LastVisibleIndex &&
                    ReferenceEquals(list.SelectedItem, selected)) return;
                using var scroll = _host.Responsiveness.Track(UiActivity.SearchScroll);
                list.ScrollIntoView(selected);
            }
            catch (Exception error)
            {
                if (!IsClosingOrClosed) _viewModel.RecordSearchTabLayoutError($"Search result scroll failed: {error.Message}");
            }
        });
    }

    private void SearchHeader_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        // The inspector can move between a shallow bottom dock and a narrow
        // side dock without resizing the host window.
        var stacked = args.NewSize.Width < 660;
        Grid.SetColumnSpan(SearchOverview, stacked ? 2 : 1);
        Grid.SetRow(SearchPageTools, stacked ? 1 : 0);
        Grid.SetColumn(SearchPageTools, stacked ? 0 : 1);
        Grid.SetColumnSpan(SearchPageTools, stacked ? 2 : 1);
        SearchPageDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool JumpingToMatch => ReferenceEquals(SearchJumpFlyout.Target, SearchHitButton);
    private long JumpLimit => JumpingToMatch ? _viewModel.SearchMatchCount : _viewModel.SearchResultPageCount;

    private void SearchHitButton_Click(object sender, RoutedEventArgs args)
    {
        if (!IsClosingOrClosed && _viewModel.CanBrowseSearchPages)
            SearchJumpFlyout.ShowAt(SearchHitButton);
    }

    private void SearchJumpFlyout_Opened(object sender, object args)
    {
        if (IsClosingOrClosed) return;
        if (!_viewModel.CanBrowseSearchPages)
        {
            SearchJumpFlyout.Hide();
            return;
        }
        var hit = JumpingToMatch;
        SearchJumpPrompt.Text = hit
            ? UiText.Format("SearchHitPrompt", "Go to match (1–{0:N0})", JumpLimit)
            : UiText.Format("SearchPagePrompt", "Go to page (1–{0})", JumpLimit);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SearchJumpInput, SearchJumpPrompt.Text);
        SearchJumpFirst.Content = hit ? UiText.Get("SearchFirstHit", "First match") : UiText.Get("SearchFirstPage", "First page");
        SearchJumpLast.Content = hit ? UiText.Get("SearchLastHit", "Last match") : UiText.Get("SearchLastPage", "Last page");
        var current = hit ? _viewModel.CurrentSearchMatchIndex : _viewModel.SearchResultPageNumber;
        SearchJumpInput.Text = current.ToString(CultureInfo.CurrentCulture);
        SearchJumpGo.IsEnabled = TryReadTarget(out _);
        SearchJumpInput.Focus(FocusState.Programmatic);
        SearchJumpInput.SelectAll();
    }

    private bool TryReadTarget(out long number) =>
        long.TryParse(SearchJumpInput.Text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out number) &&
        number >= 1 && number <= JumpLimit;

    private void SearchJumpInput_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (!IsClosingOrClosed && SearchJumpGo is not null) SearchJumpGo.IsEnabled = TryReadTarget(out _);
    }

    private async void SearchJumpInput_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsClosingOrClosed || !AppShortcuts.Matches(AppShortcutAction.ListActivate, args.Key)) return;
        args.Handled = true;
        if (TryReadTarget(out var number)) await JumpToSearchTargetAsync(number);
    }

    private async void SearchJumpGo_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        if (sender is Button { Tag: "First" }) await JumpToSearchTargetAsync(1);
        else if (sender is Button { Tag: "Last" }) await JumpToSearchTargetAsync(JumpLimit);
        else if (TryReadTarget(out var number)) await JumpToSearchTargetAsync(number);
    }

    private async Task JumpToSearchTargetAsync(long number)
    {
        if (IsClosingOrClosed) return;
        try
        {
            var hit = JumpingToMatch;
            SearchJumpFlyout.Hide();
            if (IsClosingOrClosed || !_viewModel.CanBrowseSearchPages) return;
            if (hit) await _viewModel.JumpToSearchHitAsync(number);
            else if (!await _viewModel.BrowseSearchPageAsync(checked((int)number))) return;
            if (IsClosingOrClosed || !SearchResultsListView.IsLoaded) return;
            if (_viewModel.SelectedSearchResult is not null) QueueSearchResultScroll();
            else if (!hit && _viewModel.SearchResults.Count > 0)
            {
                using var scroll = _host.Responsiveness.Track(UiActivity.SearchScroll);
                SearchResultsListView.ScrollIntoView(_viewModel.SearchResults[0]);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrClosed) { }
        catch (Exception error)
        {
            if (!IsClosingOrClosed) _viewModel.RecordSearchTabLayoutError($"Search navigation failed: {error.Message}");
        }
    }
}

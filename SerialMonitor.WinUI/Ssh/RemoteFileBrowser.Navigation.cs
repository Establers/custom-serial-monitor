using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private bool _showHidden = true;
    private bool _selectionQueued;
    private readonly TextBlock _selectionInfo = new()
    {
        FontSize = 12, Opacity = .8, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
    };

    private void NavigationKeys(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || _drag is not null || Busy || e.Handled) return;
        if (AppShortcuts.Matches(AppShortcutAction.EditorCancel, e.Key) &&
            _path.FocusState != FocusState.Unfocused && _folder is not null && _path.Text != _folder.Path)
        {
            _path.Text = _folder.Path;
            _path.SelectionStart = _path.Text.Length;
            e.Handled = true;
            return;
        }

        var refresh = AppShortcuts.Matches(AppShortcutAction.SftpRefresh, e.Key);
        var parent = AppShortcuts.Matches(AppShortcutAction.SftpParent, e.Key);
        var back = AppShortcuts.Matches(AppShortcutAction.SftpBack, e.Key);
        if (!refresh && !parent && !back) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        if (refresh) _ = Navigate(_folder?.Path);
        else if (parent && _parent.IsEnabled) _ = Navigate("..");
        else if (back) Back();
    }

    private void Back()
    {
        if (Current(_folder) && _drag is null && _history.Count > 0)
            _ = Navigate(_history[^1], back: true);
    }

    private void BackButton(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(Panel).Properties;
        if (!properties.IsXButton1Pressed || properties.IsLeftButtonPressed) return;
        e.Handled = true;
        Back();
    }

    // One update per dispatcher turn, including range selections and refreshes.
    private void ScheduleSelectionInfo()
    {
        if (_selectionQueued || _closed) return;
        _selectionQueued = _queue.TryEnqueue(() =>
        {
            _selectionQueued = false;
            if (_closed) return;
            var count = _list.SelectedItems.Count;
            if (count < 2 || !ShowingCurrentPath || _dragHint.Visibility == Visibility.Visible || _list.ItemsSource is not FileRow[] rows)
            {
                _selectionInfo.Visibility = Visibility.Collapsed;
                return;
            }
            double bytes = 0;
            var files = 0;
            // Read ranges instead of marshaling every selected WinRT item.
            foreach (var range in _list.SelectedRanges)
            {
                int last = Math.Min(range.LastIndex, rows.Length - 1);
                for (int i = range.FirstIndex; i <= last; i++)
                {
                    var entry = rows[i].Entry;
                    if (!entry.File) continue;
                    files++;
                    bytes += entry.Length;
                }
            }
            var text = UiText.Format("SftpSelectedCount", "{0:N0} selected", count);
            if (files > 0) text += "   ·   " + UiText.Format("SftpFileTotal", "Files {0}", Size(bytes));
            _selectionInfo.Text = text;
            _selectionInfo.Visibility = Visibility.Visible;
        });
    }

    // Restore only rows whose path and metadata still match. Never carry a
    // selection to a different folder, a replaced file or an excluded dotfile.
    private void ReplaceRows(FileRow[] rows, bool preserve)
    {
        var previous = _list.ItemsSource as FileRow[];
        if (!preserve || previous is null || rows.Length == 0)
        {
            _list.ItemsSource = rows;
            return;
        }
        var selected = new HashSet<RemoteEntry>();
        foreach (var range in _list.SelectedRanges)
        {
            int last = Math.Min(range.LastIndex, previous.Length - 1);
            for (int i = range.FirstIndex; i <= last; i++) selected.Add(previous[i].Entry);
        }
        var first = (_list.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? -1;
        var anchor = first >= 0 && first < previous.Length ? previous[first].Entry.Path : null;
        var scroll = FindScroll(_list);
        var offset = scroll?.VerticalOffset ?? 0;
        _list.ItemsSource = rows;
        if (selected.Count > 0)
        {
            var start = -1;
            for (int i = 0; i <= rows.Length; i++)
            {
                if (i < rows.Length && selected.Contains(rows[i].Entry))
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    _list.SelectRange(new ItemIndexRange(start, (uint)(i - start)));
                    start = -1;
                }
            }
        }
        if (anchor is null && offset <= 0) return;
        var index = Array.FindIndex(rows, row => row.Entry.Path == anchor);
        _queue.TryEnqueue(() =>
        {
            if (_closed || !_list.IsLoaded || _list.ItemsSource != rows) return;
            if (index >= 0 && index != first)
                _list.ScrollIntoView(rows[index], ScrollIntoViewAlignment.Leading);
            else if (scroll is not null) scroll.ChangeView(null, offset, null, true);
        });
    }

    private static ScrollViewer? FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindScroll(VisualTreeHelper.GetChild(node, i)) is { } scroll) return scroll;
        return null;
    }
}

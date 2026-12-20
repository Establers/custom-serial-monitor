using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using SerialMonitor.WinUI.Infrastructure;
using Workspace = SerialMonitor.WinUI.Infrastructure.TabWorkspace<SerialMonitor.WinUI.IConnectionTab>;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    // Leave room for the tab picker, close, add and three compact actions.
    private const double CompactWidth = 210;
    private const double NativeWidth = 310;
    private GroupBar? _sharedHeader;

    private void ArrangeSharedHeader()
    {
        // Keep a picker per pane whenever the name, close and add fit.
        // A shared row has its own presenter: its position is independent
        // of the active pane, which can also be in the bottom row.
        if (SplitMode && _active is { } active &&
            _bars.Any(b => b.Pane is { Bounds.Y: 0 } p && p.Bounds.Width - p.HeaderInset < 128) &&
            _workspace.Find(active) is { } pane)
        {
            _sharedHeader ??= CreateGroupBar();
            _sharedHeader.Pane = pane;
            SetHeaderActions(_sharedHeader, active);
            UpdateToolsButton(_sharedHeader);
            ArrangeHeader(_sharedHeader, pane);
        }
        else if (_sharedHeader is { } previous)
        {
            _sharedHeader = null;
            previous.Pane = null;
            _pages.Children.Remove(previous.Row);
        }
    }

    private void ArrangeHeader(GroupBar bar, Workspace.Pane pane)
    {
        var shared = ReferenceEquals(bar, _sharedHeader);
        var bounds = shared ? new PaneBounds(0, 0, _pages.ActualWidth, _pages.ActualHeight) : pane.Bounds;
        var inset = shared ? _workspace.TopRightInset : pane.HeaderInset;
        var width = bounds.Width - inset;
        // A native strip needs a whole tab plus the add and both scroll buttons.
        // Avoid measuring it with a zero-width viewport, even for a single frame.
        var compact = shared || width < NativeWidth;
        var actions = width >= CompactWidth;
        bar.Row.Visibility = Visibility.Visible;
        Canvas.SetZIndex(bar.Row, shared ? Workspace.Limit + 2 : 1);
        Place(bar.Row, bounds);
        bar.Actions.Visibility = actions ? Visibility.Visible : Visibility.Collapsed;
        bar.Actions.Margin = inset > 0 ? new Thickness(DragWidth, 0, inset - DragWidth, 0) : default;
        bar.Row.ColumnDefinitions[1].MinWidth = inset;
        bar.Strip.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        bar.Compact.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (!compact)
        {
            bar.Picker.ContextFlyout = null;
            return;
        }
        bar.Add.Visibility = width >= 112 ? Visibility.Visible : Visibility.Collapsed;
        bar.Close.Visibility = width >= 80 ? Visibility.Visible : Visibility.Collapsed;
        ((FontIcon)bar.Compact.FindName("CompactTabMenuIcon")).Glyph = actions ? "\uE70D" : "\uE712";
        bar.Picker.ContextFlyout = _items[pane.Selected].ContextFlyout;
        SetCompactCaption(bar, pane.Selected);
    }

    private void SetCompactCaption(GroupBar bar, IConnectionTab view)
    {
        var item = _items[view];
        var indicator = (Ellipse)bar.Compact.FindName("CompactTabState");
        if (item.Header is Grid { Children.Count: > 0 } header && header.Children[0] is Ellipse state)
        {
            indicator.Style = state.Style;
            indicator.Visibility = Visibility.Visible;
        }
        else indicator.Visibility = Visibility.Collapsed;
        ((FontIcon)bar.Compact.FindName("CompactRecording")).Visibility =
            view is MainWindow serial && serial.Model.FileLoggingStatus == "ON" ? Visibility.Visible : Visibility.Collapsed;
        var text = view.TabLabel;
        if (view is RemoteEditorTab { Dirty: true }) text = "* " + text;
        if (bar == _sharedHeader && _pages.ActualWidth - _workspace.TopRightInset >= 300)
            text = GroupLabel(bar, text);
        bar.Caption.Text = text;
        Label(bar.Picker, UiText.Get("TabPickerLabel", "Tab list and actions") + " · " +
            AutomationProperties.GetName(item));
    }

    private string GroupLabel(GroupBar bar, string text) =>
        UiText.Format("TabPickerGroup", "Group {0} · {1}", _bars.FindIndex(b => b.Pane == bar.Pane) + 1, text);

    private void PopulateTabPicker(GroupBar bar, MenuFlyout menu)
    {
        if (Blocked || bar.Pane is not { } pane) return;
        menu.Items.Clear();
        var view = pane.Selected;
        void Add(string name, string label, Action action)
        {
            var entry = new MenuFlyoutItem { Name = name, Text = label };
            entry.Click += (_, _) =>
            {
                if (!Blocked && _items.ContainsKey(view)) action();
            };
            menu.Items.Add(entry);
        }
        if (bar.Actions.Visibility == Visibility.Collapsed)
        {
            if (bar.Add.Visibility == Visibility.Collapsed)
                Add("NewTab", UiText.Get("TabNewConnection", "New tab"), () => { Select(view); AddNew(); });
            if (bar.Close.Visibility == Visibility.Collapsed)
                Add("CloseTab", UiText.Get("TabCloseCurrent", "Close current tab"), async () => await CloseTabAsync(view));
            var layout = new MenuFlyoutSubItem { Text = AutomationProperties.GetName(bar.Layout), Name = "TabLayout" };
            PopulateLayoutMenu(layout.Items, view);
            menu.Items.Add(layout);
            if (view is MainWindow serial)
                Add("TabTools", AutomationProperties.GetName(bar.Tools), () => ToggleTools(serial));
            if (view is not RemoteEditorTab)
                Add("TabSettings", SettingsLabel(view), async () => { Select(view); await view.ShowTabSettingsAsync(); });
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (_bars.Count > 1)
            Add("TabZoom", _workspace.Zoomed ? UiText.Get("GroupRestore", "Restore groups") :
                UiText.Get("TabPickerZoom", "Maximize group"), () => ToggleZoom(view));
        foreach (var group in _bars)
        {
            if (group.Pane is not { } source || (bar != _sharedHeader && group != bar)) continue;
            foreach (var tab in source.Tabs)
            {
                var label = bar == _sharedHeader ? GroupLabel(group, tab.TabLabel) : tab.TabLabel;
                var entry = new MenuFlyoutItem { Text = label, Tag = tab };
                if (tab == view) entry.Icon = new SymbolIcon(Symbol.Accept);
                entry.Click += (_, _) =>
                {
                    if (Blocked || !_items.ContainsKey(tab)) return;
                    Select(tab);
                    FocusActiveTab();
                };
                menu.Items.Add(entry);
            }
        }
    }
}

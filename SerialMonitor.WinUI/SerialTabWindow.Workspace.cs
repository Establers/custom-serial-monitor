using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;
using Workspace = SerialMonitor.WinUI.Infrastructure.TabWorkspace<SerialMonitor.WinUI.IConnectionTab>;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private readonly Workspace _workspace = new();
    private readonly List<GroupBar> _bars = [];
    private IEnumerable<GroupBar> Headers => _sharedHeader is null ? _bars : _bars.Append(_sharedHeader);
    private readonly Border _activeGroupStripe = new()
    {
        Width = 2, HorizontalAlignment = HorizontalAlignment.Left,
        IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        Style = (Style)Application.Current.Resources["WorkbenchAccentStyle"]
    };
    private readonly List<ResizeHandleControl> _dividers = [];
    private readonly Grid _tools = new();
    private readonly ResizeHandleControl _toolsHandle = new();
    private bool _toolsOpen;
    private double _toolsHeight = 208;
    private bool SplitMode => _bars.Count > 1;

    private sealed record GroupBar(Grid Row, TabView Strip, StackPanel Actions, Button Settings, Button Layout, Button Tools)
    {
        internal Workspace.Pane? Pane { get; set; }
        internal Grid Compact { get; } = (Grid)Row.FindName("CompactTabs");
        internal Button Picker { get; } = (Button)Row.FindName("TabPicker");
        internal Button Close { get; } = (Button)Row.FindName("CompactTabClose");
        internal Button Add { get; } = (Button)Row.FindName("CompactTabAdd");
        internal TextBlock Caption { get; } = (TextBlock)Row.FindName("CompactTabName");
    }

    private static Guid? ProfileId(IConnectionTab view) => (view as MainWindow)?.Model.SerialTab?.Id;

    private void InitializeWorkspace()
    {
        InitializeTabTitleBar();
        _layout.RowDefinitions.Add(new RowDefinition());
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.Children.Add(_pages);
        Canvas.SetZIndex(_activeGroupStripe, Workspace.Limit + 2);
        _pages.Children.Add(_activeGroupStripe);
        InitializeGestures();
        Grid.SetRow(_toolsHandle, 1);
        Grid.SetRow(_tools, 1);
        _tools.Style = (Style)Application.Current.Resources["WorkbenchSharedToolsStyle"];
        _tools.RowDefinitions.Add(new RowDefinition());
        _tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _toolsHandle.Height = Workspace.Divider;
        _toolsHandle.VerticalAlignment = VerticalAlignment.Top;
        _toolsHandle.Margin = new Thickness(0, -Workspace.Divider / 2, 0, 0);
        Canvas.SetZIndex(_toolsHandle, 2);
        ConfigureGrip(_toolsHandle);
        _toolsHandle.Visibility = _tools.Visibility = Visibility.Collapsed;
        _layout.Children.Add(_toolsHandle);
        _layout.Children.Add(_tools);
        _layout.SizeChanged += (_, _) => SizeTools();
        _pages.SizeChanged += (_, _) =>
        {
            if (_gesture?.Tab is not null) EndGesture(true);
            ArrangeWorkspace();
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) EndGesture(true);
        };
        _bars.Add(CreateGroupBar());
    }

    private GroupBar CreateGroupBar()
    {
        var row = (Grid)((DataTemplate)Application.Current.Resources["ConnectionTabRowTemplate"]).LoadContent();
        var actions = (StackPanel)row.FindName("ConnectionTabActions");
        // WinUI can register a Ctrl+F4 tooltip across the empty caption
        // before the default TabView style hides accelerator hints.
        var strip = new TabView { KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden };
        strip.Padding = default;
        strip.TabWidthMode = TabViewWidthMode.Equal;
        strip.CanReorderTabs = strip.CanDragTabs = strip.AllowDrop = false;
        row.Children.Insert(row.Children.IndexOf(actions), strip);
        Button AddButton(string name, string icon)
        {
            var button = new Button();
            button.Name = name;
            button.Content = new FontIcon { Glyph = icon, FontSize = (double)Application.Current.Resources["WorkbenchIconSize"] };
            button.Margin = new Thickness(1, 0, 2, 0);
            button.Style = (Style)Application.Current.Resources["CompactActionButtonStyle"];
            actions.Children.Add(button);
            return button;
        }
        var layout = AddButton("GroupLayoutButton", "\uE89F");
        var tools = (Button)((DataTemplate)Application.Current.Resources["GroupToolsButtonTemplate"]).LoadContent();
        actions.Children.Add(tools);
        var settings = AddButton("TabItemsButton", "\uE713");
        var bar = new GroupBar(row, strip, actions, settings, layout, tools);
        if (ExtendsContentIntoTitleBar)
        {
            var space = new Border();
            space.SizeChanged += (_, _) => QueueDragRegions();
            strip.TabStripFooter = space;
        }
        _pages.Children.Add(row);
        row.SizeChanged += (_, _) => ArrangeWorkspace();
        void AddTab()
        {
            if (Blocked || bar.Pane is not { } p) return;
            Select(p.Selected);
            AddNew();
        }
        strip.AddTabButtonClick += (_, _) => AddTab();
        bar.Add.Click += (_, _) => AddTab();
        bar.Close.Click += async (_, _) =>
        {
            if (!Blocked && bar.Pane is { } p) await CloseTabAsync(p.Selected);
        };
        Label(bar.Add, UiText.Get("TabNewConnection", "New tab"));
        Label(bar.Close, UiText.Get("TabCloseCurrent", "Close current tab"));
        var picker = new MenuFlyout();
        picker.Opening += (_, _) => PopulateTabPicker(bar, picker);
        picker.Closed += (_, _) => picker.Items.Clear();
        bar.Picker.Flyout = picker;
        strip.TabCloseRequested += async (_, e) =>
        {
            if (e.Tab.Tag is IConnectionTab view) await CloseTabAsync(view);
        };
        // Reparented items can still carry their old group's selection while
        // WinUI creates the new list. The workspace owns the initial selection.
        var loaded = false;
        strip.Loaded += (_, _) =>
        {
            if (bar.Pane is { } pane && _items.TryGetValue(pane.Selected, out var selected))
                strip.SelectedItem = selected;
            loaded = true;
        };
        strip.Unloaded += (_, _) => loaded = false;
        strip.SelectionChanged += (_, _) =>
        {
            if (loaded && !_building && !Blocked && strip.SelectedItem is TabViewItem { Tag: IConnectionTab view } &&
                bar.Pane?.Tabs.Contains(view) == true && bar.Pane.Selected != view) Select(view);
        };
        settings.Click += async (_, _) =>
        {
            if (Blocked || bar.Pane is not { } p) return;
            Select(p.Selected);
            await p.Selected.ShowTabSettingsAsync();
        };
        layout.Click += (_, _) =>
        {
            if (Blocked || bar.Pane is not { } p) return;
            Select(p.Selected);
            var flyout = new MenuFlyout();
            PopulateLayoutMenu(flyout.Items, p.Selected);
            flyout.ShowAt(layout);
        };
        tools.Click += (_, _) =>
        {
            if (bar.Pane?.Selected is MainWindow serial) ToggleTools(serial);
        };
        row.KeyDown += (_, e) =>
        {
            if (Blocked || e.Handled || !AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key)) return;
            e.Handled = true;
            if (bar.Pane?.Selected is MainWindow serial)
            {
                Select(serial);
                serial.FocusSearchBox("tab strip");
            }
        };
        return bar;
    }

    private static void Label(FrameworkElement control, string text)
    {
        AutomationProperties.SetName(control, text);
        AppToolTipService.SetToolTip(control, text);
    }

    private void EnableStrips(bool enabled)
    {
        foreach (var bar in Headers)
        {
            bar.Picker.IsEnabled = bar.Close.IsEnabled = bar.Add.IsEnabled =
                bar.Strip.IsEnabled = bar.Layout.IsEnabled = bar.Settings.IsEnabled = enabled;
            UpdateToolsButton(bar);
        }
    }

    internal void UpdateToolsButtons()
    {
        foreach (var bar in Headers) UpdateToolsButton(bar);
    }

    private static void UpdateToolsButton(GroupBar bar)
    {
        if (bar.Pane?.Selected is not MainWindow serial) return;
        bar.Tools.IsEnabled = bar.Strip.IsEnabled && serial.CanShowInspector;
        var open = serial.IsInspectorVisible;
        ((UIElement)bar.Tools.FindName("PanelFill")).Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Label(bar.Tools, !serial.CanShowInspector ? UiText.Get("GroupToolsNoRoom", "Enlarge the window to show tools") :
            open ? UiText.Get("GroupHideTools", "Hide tools") : UiText.Get("GroupTools", "Show tools"));
    }

    private static void SetHeaderActions(GroupBar bar, IConnectionTab view)
    {
        bar.Tools.Visibility = view is MainWindow ? Visibility.Visible : Visibility.Collapsed;
        bar.Settings.Visibility = view is RemoteEditorTab ? Visibility.Collapsed : Visibility.Visible;
        Label(bar.Settings, SettingsLabel(view));
        Label(bar.Layout, UiText.Get("GroupLayout", "Split or move tabs"));
    }

    // A TabViewItem must leave its previous strip before joining another. The pages
    // themselves remain siblings in _pages, even through nested splits.
    private void SyncBars(Workspace.Pane[] panes)
    {
        // A previously scrolled TabView can retain its narrow viewport and
        // offset after joining groups. Recreate just the header, keeping the
        // existing tab items, pages, sessions and selection.
        if (panes.Length == 1 && _bars.Count > 1)
        {
            foreach (var old in _bars)
            {
                old.Pane = null;
                old.Strip.TabItems.Clear();
                _pages.Children.Remove(old.Row);
            }
            _bars.Clear();
        }
        while (_bars.Count < panes.Length) _bars.Add(CreateGroupBar());
        for (var i = 0; i < _bars.Count; i++)
        {
            var bar = _bars[i];
            bar.Pane = i < panes.Length ? panes[i] : null;
            // A hidden picker must not keep a closed tab alive through its menu.
            if (bar.Picker.ContextFlyout is { } menu && (bar.Pane is null || menu != _items[bar.Pane.Selected].ContextFlyout))
                bar.Picker.ContextFlyout = null;
            var strip = bar.Strip;
            var resize = false;
            for (var j = strip.TabItems.Count - 1; j >= 0; j--)
            {
                var item = (TabViewItem)strip.TabItems[j];
                if (bar.Pane is { } p && p.Tabs.Contains((IConnectionTab)item.Tag)) continue;
                resize |= item.ActualWidth <= (double)Application.Current.Resources["TabViewItemMinWidth"];
                strip.TabItems.RemoveAt(j);
            }
            // WinUI can keep reserving the scroll buttons after overflow ends.
            if (resize)
            {
                strip.TabWidthMode = TabViewWidthMode.SizeToContent;
                strip.TabWidthMode = TabViewWidthMode.Equal;
            }
        }
        while (_bars.Count > panes.Length)
        {
            _pages.Children.Remove(_bars[^1].Row);
            _bars.RemoveAt(_bars.Count - 1);
        }
        foreach (var bar in _bars)
        {
            var pane = bar.Pane!;
            var items = bar.Strip.TabItems;
            for (var i = 0; i < pane.Tabs.Count; i++)
            {
                var item = _items[pane.Tabs[i]];
                if (i < items.Count && ReferenceEquals(items[i], item)) continue;
                var old = items.IndexOf(item);
                if (old >= 0) items.RemoveAt(old);
                item.IsSelected = pane.Tabs[i] == pane.Selected;
                items.Insert(i, item);
            }
            bar.Strip.SelectedItem = _items[pane.Selected];
            SetHeaderActions(bar, pane.Selected);
        }
    }

    private void RefreshWorkspace() => RefreshWorkspaceCore(null);

    private void RefreshWorkspaceCore(MainWindow? previous)
    {
        if (_building || _workspace.Active is not { } next) return;
        using var work = UiWorkScope.Start();
        _building = true;
        try
        {
            _active = next;
            var serial = next as MainWindow;
            _group.Active = serial?.Model;
            _selected(serial);
            if (previous is not null && serial is not null)
            {
                var bar = _bars[0];
                if (!ReferenceEquals(bar.Strip.SelectedItem, _items[next])) bar.Strip.SelectedItem = _items[next];
                previous.SetTabState(false, false);
                serial.SetTabState(true, true);
            }
            else
            {
                var panes = _workspace.Panes.ToArray();
                SyncBars(panes);
                UpdateOrder();
                var split = SplitMode;
                foreach (var view in _items.Keys)
                {
                    var visible = view == next || split && panes.Any(p => p.Selected == view);
                    view.SetTabState(visible, view == next);
                    if (view is MainWindow window)
                        window.SetSplitPresentation(split ? _tools : null, _toolsOpen);
                }
                foreach (var group in panes) ConsolidateEditors(group.Tabs, group.Selected);
            }
            UpdateToolsButtons();
            if (serial is not null) ApplyTheme(serial, serial.Content is FrameworkElement root ? root.RequestedTheme : ElementTheme.Default);
            next.RefreshHeader();
            if (previous is null)
            {
                SizeTools();
                SyncDividers();
            }
        }
        finally { _building = false; }
        // A compact picker needs a fresh caption and menu. A full-width
        // single strip already owns the whole client area, including after
        // a resize. Update only the selected page's inset in that case.
        if (previous is not null && next is MainWindow page &&
            _bars[0].Strip.Visibility == Visibility.Visible &&
            _bars[0].Pane is { } pane && pane.Bounds.Width == _pages.ActualWidth &&
            pane.Bounds.Height == _pages.ActualHeight && _pages.ActualHeight > 0)
        {
            page.SetTabStripHeight(Math.Min(pane.Bounds.Height, _bars[0].Row.ActualHeight));
            Place(page, pane.Bounds);
            QueueDragRegions();
        }
        else ArrangeWorkspace();
    }

    private void ToggleTools()
    {
        if (SplitMode && _active is MainWindow serial) ToggleTools(serial);
    }

    private void ToggleTools(MainWindow serial)
    {
        if (Blocked) return;
        if (!SplitMode)
        {
            serial.ToggleInspectorCollapsed();
            return;
        }
        // An inactive pane's button opens its own tools, even if a different pane's tools are visible.
        _toolsOpen = !serial.IsInspectorVisible;
        _workspace.Select(serial);
        RefreshWorkspace();
    }

    internal bool ShowSplitTools(MainWindow requester)
    {
        if (Blocked || !SplitMode || !ReferenceEquals(_active, requester)) return false;
        if (!_toolsOpen) ToggleTools();
        return true;
    }

    private double ToolsHeight(int rows)
    {
        if (!_toolsOpen) return (double)Application.Current.Resources["WorkbenchFooterHeight"];
        // Leave the tab, connection and TX rows plus a few log lines in each pane.
        var height = _layout.ActualHeight;
        var limit = Math.Min(height * .48, height - 110 * rows);
        return Math.Min(_toolsHeight, Math.Max(80, limit));
    }

    private void SizeTools()
    {
        var show = SplitMode && _active is MainWindow;
        _tools.Visibility = _toolsHandle.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) _tools.Height = ToolsHeight(_workspace.RowCount);
    }

    private void Place(FrameworkElement child, PaneBounds b)
    {
        // Snap the same absolute boundary for both neighbours. Rounding a width
        // independently from its offset can leave a one-pixel seam at 125% DPI.
        var parent = child == _preview ? _layout : _pages;
        var scale = parent.XamlRoot?.RasterizationScale ?? 1;
        double Snap(double edge) => Math.Round(edge * scale) / scale;
        var margin = new Thickness(Math.Max(0, Snap(b.X)), Math.Max(0, Snap(b.Y)),
            Math.Max(0, parent.ActualWidth - Snap(b.X + b.Width)),
            Math.Max(0, parent.ActualHeight - Snap(b.Y + b.Height)));
        if (!child.Margin.Equals(margin)) child.Margin = margin;
    }

    private void ArrangeWorkspace()
    {
        if (_building || _pages.ActualWidth <= 0 || _pages.ActualHeight <= 0) return;
        using var work = UiWorkScope.Start();
        _workspace.TopRightInset = TopRightInset;
        _workspace.Arrange(new PaneBounds(0, 0, _pages.ActualWidth, _pages.ActualHeight));
        _activeGroupStripe.Visibility = SplitMode ? Visibility.Visible : Visibility.Collapsed;
        ArrangeSharedHeader();
        foreach (var bar in _bars)
        {
            if (bar.Pane is not { } p)
            {
                bar.Row.Visibility = Visibility.Collapsed;
                continue;
            }
            var b = p.Bounds;
            var header = b.Y == 0 ? _sharedHeader ?? bar : bar;
            if (ReferenceEquals(header, bar)) ArrangeHeader(bar, p);
            else bar.Row.Visibility = Visibility.Collapsed;
            var h = Math.Min(b.Height, header.Row.ActualHeight);
            if (SplitMode && p.Selected == _active)
                Place(_activeGroupStripe, b with { Height = h });
            if (p.Selected is MainWindow serial)
            {
                serial.SetTabStripHeight(h);
                Place(serial, b);
            }
            else Place(p.Selected.Page, b with { Y = b.Y + h, Height = b.Height - h });
        }
        foreach (var grip in _dividers)
            Place(grip, ((Workspace.Split)grip.Tag).Handle);
        QueueDragRegions();
    }
}

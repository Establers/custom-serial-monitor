using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using Workspace = SerialMonitor.WinUI.Infrastructure.TabWorkspace<SerialMonitor.WinUI.IConnectionTab>;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private readonly Workspace _workspace = new();
    private readonly List<GroupBar> _bars = [];
    private readonly List<ResizeHandleControl> _dividers = [];
    private readonly Grid _tools = new();
    private readonly ResizeHandleControl _toolsHandle = new();
    private bool _toolsOpen;
    private double _toolsHeight = 208;
    private bool SplitMode => _bars.Count > 1 && !_workspace.Zoomed;

    private sealed record GroupBar(Grid Row, TabView Strip, Button Settings, Button Layout, Button Zoom, Border Accent)
    {
        internal Workspace.Pane? Pane { get; set; }
    }

    private static Guid? ProfileId(IConnectionTab view) => (view as MainWindow)?.Model.SerialTab?.Id;

    private void InitializeWorkspace()
    {
        _layout.RowDefinitions.Add(new RowDefinition());
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.Children.Add(_pages);
        InitializeGestures();
        Grid.SetRow(_toolsHandle, 1);
        Grid.SetRow(_tools, 2);
        _tools.RowDefinitions.Add(new RowDefinition());
        _tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _toolsHandle.Height = Workspace.Divider;
        ConfigureGrip(_toolsHandle);
        _toolsHandle.Visibility = _tools.Visibility = Visibility.Collapsed;
        _layout.Children.Add(_toolsHandle);
        _layout.Children.Add(_tools);
        _layout.SizeChanged += (_, _) => SizeTools();
        _pages.SizeChanged += (_, _) => ArrangeWorkspace();
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) EndGesture(true);
        };
        CreateGroupBar();
    }

    private void CreateGroupBar()
    {
        var row = (Grid)((DataTemplate)Application.Current.Resources["ConnectionTabRowTemplate"]).LoadContent();
        var strip = _bars.Count == 0 ? _strip : new TabView();
        strip.TabWidthMode = TabViewWidthMode.Equal;
        strip.Padding = new Thickness(0, 2, 0, 0);
        strip.CanReorderTabs = strip.CanDragTabs = strip.AllowDrop = false;
        row.Children.Add(strip);
        Button AddButton(string name, string icon, Button? existing = null)
        {
            var button = existing ?? new Button();
            button.Name = name;
            button.Content = new FontIcon { Glyph = icon, FontSize = 13 };
            button.Margin = new Thickness(2, 2, 3, 0);
            button.Style = (Style)Application.Current.Resources["CompactActionButtonStyle"];
            Grid.SetColumn(button, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(button);
            return button;
        }
        var layout = AddButton("GroupLayoutButton", "\uE89F");
        var zoom = AddButton("GroupZoomButton", "\uE740");
        var settings = AddButton("TabItemsButton", "\uE713", _bars.Count == 0 ? _tabSettings : null);
        var accent = new Border
        {
            Height = 2, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
            Background = AccentBrush()
        };
        Grid.SetColumnSpan(accent, row.ColumnDefinitions.Count);
        row.Children.Add(accent);
        var bar = new GroupBar(row, strip, settings, layout, zoom, accent);
        _bars.Add(bar);
        _pages.Children.Add(row);
        row.SizeChanged += (_, _) => ArrangeWorkspace();
        strip.AddTabButtonClick += (_, _) =>
        {
            if (Blocked || bar.Pane is not { } p) return;
            Select(p.Selected);
            AddNew();
        };
        strip.TabCloseRequested += async (_, e) =>
        {
            if (e.Tab.Tag is IConnectionTab view) await CloseTabAsync(view);
        };
        strip.SelectionChanged += (_, _) =>
        {
            if (!_building && !Blocked && strip.SelectedItem is TabViewItem { Tag: IConnectionTab view } &&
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
            var flyout = new MenuFlyout();
            PopulateLayoutMenu(flyout.Items, p.Selected);
            flyout.ShowAt(layout);
        };
        zoom.Click += (_, _) =>
        {
            if (bar.Pane is { } p) ToggleZoom(p.Selected);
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
    }

    private static Action BindTabSelection(TabViewItem item)
    {
        var header = (Grid)item.Header;
        var line = new Border
        {
            Name = "TabSelectionLine",
            Style = (Style)Application.Current.Resources["ConnectionTabSelectionStyle"]
        };
        Grid.SetColumnSpan(line, header.ColumnDefinitions.Count);
        header.Children.Add(line);
        var labels = header.Children.OfType<TextBlock>().ToArray();
        void Update()
        {
            line.Visibility = item.IsSelected ? Visibility.Visible : Visibility.Collapsed;
            var weight = item.IsSelected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            foreach (var label in labels) label.FontWeight = weight;
        }
        Update();
        var token = item.RegisterPropertyChangedCallback(TabViewItem.IsSelectedProperty, (_, _) => Update());
        return () => item.UnregisterPropertyChangedCallback(TabViewItem.IsSelectedProperty, token);
    }

    private static SolidColorBrush AccentBrush() => new(
        new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent));

    private static void Label(FrameworkElement control, string text)
    {
        AutomationProperties.SetName(control, text);
        AppToolTipService.SetToolTip(control, text);
    }

    private void EnableStrips(bool enabled)
    {
        foreach (var bar in _bars)
            bar.Strip.IsEnabled = bar.Zoom.IsEnabled = bar.Layout.IsEnabled = bar.Settings.IsEnabled = enabled;
    }

    // A TabViewItem must leave its previous strip before joining another. The pages
    // themselves remain siblings in _pages, even through zoom and nested splits.
    private void SyncBars(Workspace.Pane[] panes)
    {
        while (_bars.Count < panes.Length) CreateGroupBar();
        for (var i = 0; i < _bars.Count; i++)
        {
            var bar = _bars[i];
            bar.Pane = i < panes.Length ? panes[i] : null;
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
                items.Insert(i, item);
            }
            bar.Strip.SelectedItem = _items[pane.Selected];
            var visible = !_workspace.Zoomed || pane.Selected == _active;
            bar.Row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            bar.Accent.Visibility = SplitMode && _active == pane.Selected ? Visibility.Visible : Visibility.Collapsed;
            bar.Zoom.Visibility = panes.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            ((FontIcon)bar.Zoom.Content).Glyph = _workspace.Zoomed ? "\uE73F" : "\uE740";
            Label(bar.Zoom, ZoomLabel);
            bar.Settings.Visibility = pane.Selected is RemoteEditorTab ? Visibility.Collapsed : Visibility.Visible;
            Label(bar.Settings, SettingsLabel(pane.Selected));
            Label(bar.Layout, UiText.Get("GroupLayout", "Split or move tabs"));
        }
    }

    private void RefreshWorkspace()
    {
        if (_building || _workspace.Active is not { } next) return;
        _building = true;
        try
        {
            _active = next;
            var serial = next as MainWindow;
            _group.Active = serial?.Model;
            _selected(serial);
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
            if (serial is not null) ApplyTheme(serial, serial.Content is FrameworkElement root ? root.RequestedTheme : ElementTheme.Default);
            next.RefreshHeader();
            SizeTools();
            SyncDividers();
        }
        finally { _building = false; }
        ArrangeWorkspace();
    }

    private void ToggleTools()
    {
        if (Blocked || !SplitMode) return;
        _toolsOpen = !_toolsOpen;
        RefreshWorkspace();
    }

    internal bool ShowSplitTools(MainWindow requester)
    {
        if (Blocked || !SplitMode || !ReferenceEquals(_active, requester)) return false;
        if (!_toolsOpen) ToggleTools();
        return true;
    }

    private void SizeTools()
    {
        var show = SplitMode && _active is MainWindow;
        _tools.Visibility = _toolsHandle.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            _tools.Height = _toolsOpen ? Math.Min(_toolsHeight, Math.Max(40, _layout.ActualHeight * .48)) : 26;
    }

    private void Place(FrameworkElement child, PaneBounds b)
    {
        var x = Math.Max(0, b.X);
        var y = Math.Max(0, b.Y);
        child.Margin = new Thickness(x, y, Math.Max(0, _pages.ActualWidth - x - b.Width),
            Math.Max(0, _pages.ActualHeight - y - b.Height));
    }

    private void ArrangeWorkspace()
    {
        if (_building || _pages.ActualWidth <= 0 || _pages.ActualHeight <= 0) return;
        _workspace.Arrange(new PaneBounds(0, 0, _pages.ActualWidth, _pages.ActualHeight));
        foreach (var bar in _bars)
        {
            if (bar.Pane is not { } p || bar.Row.Visibility != Visibility.Visible) continue;
            var b = p.Bounds;
            Place(bar.Row, b);
            var h = Math.Min(b.Height, bar.Row.ActualHeight);
            if (p.Selected is MainWindow serial)
            {
                serial.SetTabStripHeight(h);
                Place(serial, b);
            }
            else Place(p.Selected.Page, b with { Y = b.Y + h, Height = b.Height - h });
        }
        foreach (var grip in _dividers)
            Place(grip, ((Workspace.Split)grip.Tag).Handle);
    }
}

using System.ComponentModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using Windows.Graphics;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow : Window
{
    private readonly Grid _layout = new();
    private readonly Grid _pages = new();
    private readonly TabView _strip = new()
    {
        TabWidthMode = TabViewWidthMode.SizeToContent,
        CanReorderTabs = true,
        CanDragTabs = true,
        AllowDrop = true
    };
    private readonly Dictionary<MainWindow, TabViewItem> _items = [];
    private readonly LinkedList<SerialTabSettings> _closed = new();
    private readonly Action<MainWindow> _selected;
    private SerialTabGroup _group = null!;
    private MainWindow? _active;
    private bool _closing, _allowClose, _building;
    private readonly Lazy<Task<CoreWebView2Environment>> _environment;
    private readonly TaskCompletionSource _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<CoreWebView2Environment> WebEnvironment => _environment.Value;

    internal SerialTabWindow(Action<MainWindow> selected)
    {
        _selected = selected;
        _environment = new(CreateWebEnvironmentAsync);
        Title = "Serial Monitor";
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _layout.Children.Add(_strip);
        Grid.SetRow(_pages, 1);
        _layout.Children.Add(_pages);
        Content = _layout;
        AppWindow.Resize(new SizeInt32(1200, 800));
        AppWindow.Closing += WindowClosing;
        _strip.AddTabButtonClick += (_, _) => AddNew();
        _strip.TabCloseRequested += async (_, e) => { if (e.Tab.Tag is MainWindow view) await CloseTabAsync(view); };
        _strip.TabDragCompleted += (_, _) => UpdateOrder();
        _strip.SelectionChanged += (_, _) =>
        {
            if (!_building && !_closing && _strip.SelectedItem is TabViewItem { Tag: MainWindow view })
                Select(view);
        };
        _layout.PreviewKeyDown += OnShortcut;
        RegisterNotifications();
    }

    internal async Task OpenAsync()
    {
        var service = AppContext.TryGetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", out var temporary) && temporary
            ? new ProfileService { DefaultProfilePath = System.IO.Path.Combine(RuntimeInstanceStorage.Current.DiagnosticsDirectory, "tabs.json") }
            : new ProfileService();
        var profile = await service.LoadAsync(service.DefaultProfilePath, CancellationToken.None);
        _group = new SerialTabGroup(service, profile);
        if (profile.SerialTabs is not { Count: > 0 } tabs)
        {
            var first = SerialTabSettings.Capture(profile);
            try
            {
                var aliases = await new PortAliasService().LoadAsync(CancellationToken.None);
                first.Alias = aliases.GetValueOrDefault(first.Serial.PortName) ?? "";
            }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Tabs.LegacyAlias", ex); }
            tabs = [first];
        }

        _building = true;
        foreach (var tab in tabs) AddPage(tab);
        _building = false;
        Select(_items.Keys.FirstOrDefault(v => v.Model.SerialTab!.Id == profile.SelectedSerialTabId)
            ?? _items.Keys.First());
        _group.Rebalance();
    }

    private MainWindow AddPage(SerialTabSettings tab)
    {
        var view = new MainWindow(this, _group, tab);
        var vm = view.Model;
        var item = new TabViewItem { Tag = view, IsClosable = true };
        var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis };
        var badge = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.Orange) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        header.Children.Add(dot);
        header.Children.Add(text);
        header.Children.Add(badge);
        item.Header = header;
        long seen = 0;
        void Update()
        {
            var total = vm.TabEventTotal;
            if (_active == view || total < seen) seen = total;
            dot.Fill = new SolidColorBrush(vm.IsAutoReconnectRunning || vm.IsBusy ? Microsoft.UI.Colors.Orange :
                vm.IsConnected ? Microsoft.UI.Colors.MediumSeaGreen :
                vm.PortFaulted ? Microsoft.UI.Colors.IndianRed : Microsoft.UI.Colors.Gray);
            text.Text = vm.TabLabel;
            badge.Text = (vm.FileLoggingEnabled ? "REC " : "") + (total > seen ? $"{total - seen:N0}" : "");
            var title = $"{text.Text} · {vm.ConnectionStateText} {badge.Text}";
            ToolTipService.SetToolTip(item, title);
            AutomationProperties.SetName(item, title);
            if (_active == view) Title = $"{vm.TabLabel} - Serial Monitor";
        }
        view.RefreshHeader = Update;
        vm.PropertyChanged += HeaderChanged;
        void HeaderChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(vm.SelectedActualPortName) or nameof(vm.ConnectionStateText)
                or nameof(vm.IsConnected) or nameof(vm.FileLoggingEnabled) or nameof(vm.IsAutoReconnectRunning)
                or nameof(vm.IsBusy) or nameof(vm.TabEventTotal)) Update();
        }
        Update();
        Microsoft.UI.Xaml.Input.DoubleTappedEventHandler rename = async (_, e) =>
        {
            e.Handled = true;
            await RenameAsync(view);
        };
        header.DoubleTapped += rename;
        var menu = new MenuFlyout();
        void ActionItem(string label, Action action)
        {
            var option = new MenuFlyoutItem { Text = label };
            option.Click += (_, _) => action();
            menu.Items.Add(option);
        }
        ActionItem("탭 이름 변경", async () => await RenameAsync(view));
        ActionItem("탭 복제", () => Duplicate(view));
        ActionItem("탭 설정", async () => { Select(view); await view.ShowItemsAsync(); });
        ActionItem("닫은 탭 다시 열기", Reopen);
        ActionItem("탭 닫기", async () => await CloseTabAsync(view));
        item.ContextFlyout = menu;
        Microsoft.UI.Xaml.Input.PointerEventHandler close = async (_, e) =>
        {
            if (!e.GetCurrentPoint(item).Properties.IsMiddleButtonPressed) return;
            e.Handled = true;
            await CloseTabAsync(view);
        };
        item.AddHandler(UIElement.PointerPressedEvent, close, true);
        view.ReleaseHeader = () =>
        {
            vm.PropertyChanged -= HeaderChanged;
            header.DoubleTapped -= rename;
            item.RemoveHandler(UIElement.PointerPressedEvent, close);
            view.RefreshHeader = static () => { };
            view.ReleaseHeader = static () => { };
        };
        _items.Add(view, item);
        view.SetTabVisibility(false);
        _pages.Children.Add(view);
        _strip.TabItems.Add(item);
        return view;
    }

    private bool Blocked => _closing || _active?.HasDialog == true;
    private void AddNew()
    {
        if (!Blocked) OpenTab(_group.NewTab());
    }

    private void Duplicate(MainWindow source)
    {
        if (Blocked || !source.Model.TabReady || source.Model.ResetPending) return;
        var copy = source.Model.SnapshotTab();
        copy.PrepareDuplicate();
        OpenTab(copy);
    }

    private void Reopen()
    {
        if (Blocked || _closed.Last is not { } saved) return;
        _closed.RemoveLast();
        OpenTab(saved.Value);
    }

    private void OpenTab(SerialTabSettings settings)
    {
        Select(AddPage(settings));
        _group.Rebalance();
    }

    private void UpdateOrder()
    {
        if (_strip.TabItems.Count != _items.Count) return;
        var order = _strip.TabItems.Cast<TabViewItem>().Select(item => ((MainWindow)item.Tag).Model).ToArray();
        _group.Tabs.Clear();
        _group.Tabs.AddRange(order);
    }

    internal void ApplyTheme(MainWindow view, ElementTheme theme)
    {
        if (_active == view) _layout.RequestedTheme = theme;
    }

    private void Select(MainWindow view)
    {
        if (_active == view || !_items.TryGetValue(view, out var item)) return;
        _active?.RefreshHeader();
        _active?.SetTabVisibility(false);
        _active = view;
        _group.Active = view.Model;
        _selected(view);
        _strip.SelectedItem = item;
        view.SetTabVisibility(true);
        ApplyTheme(view, view.Content is FrameworkElement root ? root.RequestedTheme : ElementTheme.Default);
        view.RefreshHeader();
    }

    internal void Cycle(bool previous)
    {
        if (Blocked) return;
        var next = InspectorTabNavigation.Move(_strip.SelectedIndex, _strip.TabItems.Count, previous);
        if (next >= 0) _strip.SelectedIndex = next;
    }

    private void OnShortcut(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (Blocked || e.Handled) return;
        var previous = AppShortcuts.Matches(AppShortcutAction.PreviousTab, e.Key);
        if (previous || AppShortcuts.Matches(AppShortcutAction.NextTab, e.Key))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) Cycle(previous);
        }
        else if (AppShortcuts.Matches(AppShortcutAction.ReopenSerialTab, e.Key))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) Reopen();
        }
        else if (AppShortcuts.Matches(AppShortcutAction.NewSerialTab, e.Key))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) AddNew();
        }
    }

    internal void TerminalTabCommand(MainWindow source, string? action)
    {
        if (source != _active) return;
        if (action == "new") AddNew();
        if (action == "reopen") Reopen();
    }

    private async Task RenameAsync(MainWindow view)
    {
        if (Blocked) return;
        Select(view);
        var input = new TextBox { Text = view.Model.SerialTab!.Alias, MaxLength = 64, PlaceholderText = "예: 메인보드" };
        if (!await ConfirmAsync("탭 이름 변경", input, "적용")) return;
        try
        {
            view.Model.WindowAlias = view.Model.SerialTab.Alias = PortAliasService.NormalizeAlias(input.Text);
            view.RefreshHeader();
        }
        catch (ArgumentException) { view.Model.ReportDialogError("한 줄로 된 이름을 입력하세요."); }
    }

    private async Task<bool> ConfirmAsync(string title, object content, string accept)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _layout.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = accept, CloseButtonText = "취소", DefaultButton = content is TextBox ? ContentDialogButton.Primary : ContentDialogButton.Close
        };
        return _active is not null && await _active.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmCloseAsync(IEnumerable<MainWindow> targets)
    {
        var lines = targets.Select(t => (t.Model.TabLabel, Jobs: t.Model.ActiveJobs()))
            .Where(t => t.Jobs.Count > 0).Select(t => $"{t.TabLabel}  ·  {string.Join(", ", t.Jobs)}").ToList();
        if (lines.Count == 0) return true;
        var message = string.Join("\n", lines) + "\n\n작업과 연결을 중지합니다. 기록 중인 파일은 남은 로그를 저장하고 닫습니다.";
        return await ConfirmAsync("작업을 중지하고 닫을까요?", message, "중지하고 닫기");
    }

    private async Task CloseTabAsync(MainWindow view)
    {
        if (Blocked || !_items.ContainsKey(view)) return;
        if (_items.Count == 1) { await ShutdownWindowAsync(); return; }
        _closing = true;
        try
        {
            if (!await ConfirmCloseAsync(new[] { view })) return;
            var settings = view.Model.SnapshotTab();
            var wasActive = view == _active;
            _strip.IsEnabled = false;
            await view.ShutdownTabAsync();
            view.ReleaseHeader();
            _group.Detach(view.Model);
            var index = _strip.TabItems.IndexOf(_items[view]);
            var item = _items[view];
            _strip.TabItems.RemoveAt(index);
            item.Tag = null;
            item.Header = null;
            item.ContextFlyout = null;
            _pages.Children.Remove(view);
            _items.Remove(view);
            if (wasActive)
            {
                _active = null;
                Select((MainWindow)((TabViewItem)_strip.TabItems[Math.Min(index, _items.Count - 1)]).Tag);
            }
            _closed.AddLast(settings);
            if (_closed.Count > 10) _closed.RemoveFirst();
            if (_active is not null) _strip.SelectedItem = _items[_active];
            if (!string.IsNullOrEmpty(view.Model.ShutdownFileFlushError))
                _active?.Model.ReportDialogError(view.Model.ShutdownFileFlushError);
        }
        catch (Exception ex) { Report(ex); }
        finally { _strip.IsEnabled = true; _closing = false; }
    }

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        await ShutdownWindowAsync();
    }

    private async Task ShutdownWindowAsync()
    {
        if (Blocked) return;
        _closing = true;
        try
        {
            if (!await ConfirmCloseAsync(_items.Keys)) return;
            UpdateOrder();
            _group.BeginExit();
            _layout.IsHitTestVisible = false;
            AppWindow.Hide();
            await Task.WhenAll(_items.Keys.Select(t => t.ShutdownTabAsync()));
            await ReleaseEnvironmentAsync();
            foreach (var view in _items.Keys) view.ReleaseHeader();
            _allowClose = true;
            UnregisterNotifications();
            DispatcherQueue.TryEnqueue(Close);
        }
        catch (Exception ex) { Report(ex); }
        finally { _closing = false; }
    }

    private void Report(Exception ex)
    {
        RuntimeDiagnostics.RecordError("SerialTabWindow", ex);
        _active?.Model.ReportDialogError(ex.Message);
    }

    private async Task<CoreWebView2Environment> CreateWebEnvironmentAsync()
    {
        var storage = RuntimeInstanceStorage.Current;
        await storage.PrepareWebViewDirectoryAsync(CancellationToken.None);
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, storage.WebViewUserDataFolder,
            new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess = true });
        if (!string.Equals(System.IO.Path.GetFullPath(environment.UserDataFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar),
            storage.WebViewUserDataFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("WebView2 did not use this instance's isolated user data folder.");
        environment.BrowserProcessExited += (_, _) => _browserExited.TrySetResult();
        return environment;
    }

    private async Task ReleaseEnvironmentAsync()
    {
        try
        {
            if (_environment.IsValueCreated) await _browserExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException) { }
        try { await RuntimeInstanceStorage.Current.ReleaseWebViewDirectoryAsync(_browserExited.Task.IsCompleted)
            .WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Tabs.WebViewCleanup", ex); }
    }
}

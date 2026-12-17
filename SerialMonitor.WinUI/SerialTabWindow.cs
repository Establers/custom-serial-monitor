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
    private const double CompactTabWidth = 100;
    private readonly Grid _layout = new();
    private readonly Grid _pages = new();
    private readonly TextBlock _settingsCaption = new();
    private readonly TabView _strip = new()
    {
        TabWidthMode = TabViewWidthMode.SizeToContent,
        Padding = new Thickness(0, 2, 0, 0),
        CanReorderTabs = true,
        CanDragTabs = true,
        AllowDrop = true
    };
    private readonly Dictionary<IConnectionTab, TabViewItem> _items = [];
    private readonly LinkedList<ClosedTab> _closed = new();
    private readonly Action<MainWindow?> _selected;
    private SerialTabGroup _group = null!;
    private IConnectionTab? _active;
    private bool _closing, _allowClose, _building;
    private Task<CoreWebView2Environment>? _environment;
    private TaskCompletionSource _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _webViewDirectoryReady;

    // Only the dispatcher requests environments. Share an in-progress attempt,
    // but allow a later tab or reconnect to recover from startup or browser loss.
    internal Task<CoreWebView2Environment> WebEnvironment
    {
        get
        {
            if (_environment is null || _environment.IsFaulted || _environment.IsCanceled || _browserExited.Task.IsCompleted)
            {
                _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _environment = CreateWebEnvironmentAsync(_browserExited);
            }
            return _environment;
        }
    }

    internal SerialTabWindow(Action<MainWindow?> selected)
    {
        _selected = selected;
        Title = "Serial Monitor";
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var stripRow = new Grid();
        stripRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stripRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stripRow.Children.Add(_strip);
        var settingsText = UiText.Get("SerialTabSettingsLabel", "Tab settings");
        var settingsLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        settingsLabel.Children.Add(new FontIcon { Glyph = "\uE713", FontSize = 13 });
        _settingsCaption.Text = settingsText;
        settingsLabel.Children.Add(_settingsCaption);
        var settings = new Button
        {
            Name = "TabItemsButton", Content = settingsLabel, Margin = new Thickness(4, 2, 5, 0),
            Style = (Style)Application.Current.Resources["CompactActionButtonStyle"]
        };
        AutomationProperties.SetName(settings, settingsText);
        AppToolTipService.SetToolTip(settings, settingsText);
        settings.Click += async (_, _) =>
        {
            if (!Blocked && _active is { } view) await view.ShowTabSettingsAsync();
        };
        Grid.SetColumn(settings, 1);
        stripRow.Children.Add(settings);
        _layout.Children.Add(stripRow);
        Grid.SetRow(_pages, 1);
        _layout.Children.Add(_pages);
        Content = _layout;
        AppWindow.Resize(new SizeInt32(1200, 800));
        AppWindow.Closing += WindowClosing;
        _strip.SizeChanged += (_, _) => SizeHeaders();
        _strip.AddTabButtonClick += (_, _) => AddNew();
        _strip.TabCloseRequested += async (_, e) => { if (e.Tab.Tag is IConnectionTab view) await CloseTabAsync(view); };
        _strip.TabDragCompleted += (_, _) => UpdateOrder();
        _strip.SelectionChanged += (_, _) =>
        {
            if (!_building && !_closing && _strip.SelectedItem is TabViewItem { Tag: IConnectionTab view })
                Select(view);
        };
        stripRow.KeyDown += (_, e) =>
        {
            if (Blocked || e.Handled || !AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key)) return;
            e.Handled = true;
            (_active as MainWindow)?.FocusSearchBox("tab strip");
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
        _sshProfiles = new(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(service.DefaultProfilePath)!, "ssh"));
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
        Select(_items.Keys.OfType<MainWindow>().FirstOrDefault(v => v.Model.SerialTab!.Id == profile.SelectedSerialTabId)
            ?? _items.Keys.First());
        _group.Rebalance();
    }

    private void SizeHeaders()
    {
        if (_items.Count == 0 || _strip.ActualWidth <= 0) return;
        _settingsCaption.Visibility = _items.Count >= 4 && _layout.ActualWidth < 930
            ? Visibility.Collapsed : Visibility.Visible;
        // Reserve space for the add button and each native tab's padding/close button.
        // Below the minimum, leave horizontal navigation to TabView.
        var width = Math.Clamp(Math.Floor((_strip.ActualWidth - 48) / _items.Count) - 52, 124, 190);
        foreach (var (page, item) in _items)
        {
            if (page is SshTab || item.Header is not Grid header || header.MaxWidth == width) continue;
            header.MaxWidth = width;
            page.RefreshHeader();
        }
    }

    private static (string Label, string Style) LogIndicator(string status) => status switch
    {
        "ON" => (UiText.Get("TabLogSaving", "Saving"), "SerialTabSavingStyle"),
        "WAITING" => (UiText.Get("TabLogWaiting", "Pending"), "SerialTabAttentionStyle"),
        "PAUSED" => (UiText.Get("TabLogPaused", "Paused"), "SerialTabAttentionStyle"),
        "WARN" => (UiText.Get("TabLogWarning", "Log warning"), "SerialTabAttentionStyle"),
        "FAULT" => (UiText.Get("TabLogError", "Log error"), "SerialTabErrorStyle"),
        "STARTING" => (UiText.Get("TabLogStarting", "Starting"), "SerialTabSavingStyle"),
        "STOPPING" => (UiText.Get("TabLogStopping", "Stopping"), "SerialTabSavingStyle"),
        _ => ("", "SerialTabSavingStyle")
    };

    private static TabViewItem ConnectionTabItem(IConnectionTab view) => new()
    {
        Tag = view, IsClosable = true, MinWidth = CompactTabWidth,
        // A serial tab can also carry a port, logging warnings and unread events.
        MaxWidth = view is SshTab ? CompactTabWidth : double.PositiveInfinity
    };

    private static TextBlock TabCaption() => new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = Microsoft.UI.Text.FontWeights.Normal
    };

    private MainWindow AddPage(SerialTabSettings tab)
    {
        var view = new MainWindow(this, _group, tab);
        var vm = view.Model;
        var item = ConnectionTabItem(view);
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var alias = TabCaption();
        var port = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.Normal };
        var logging = new TextBlock { Name = "TabLogStatus" };
        var saveIcon = new FontIcon { Glyph = "\uE74E", FontSize = 12, Margin = new Thickness(5, 0, 0, 0) };
        var events = new TextBlock { Name = "TabUnreadEvents", Style = (Style)Application.Current.Resources["SerialTabUnreadStyle"] };
        // Only the optional alias may be ellipsized. Keep the port and status visible.
        var header = new Grid { MaxWidth = 190 };
        foreach (var element in new FrameworkElement[] { dot, alias, port, logging, saveIcon, events })
        {
            Grid.SetColumn(element, header.ColumnDefinitions.Count);
            header.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = element == alias ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            });
            header.Children.Add(element);
        }
        item.Header = header;
        long seen = 0;
        string? previousTitle = null;
        string? previousStyle = null;
        string? previousStatus = null;
        void Update()
        {
            var total = vm.TabEventTotal;
            if (ReferenceEquals(_active, view) || total < seen) seen = total;
            var style = vm.IsAutoReconnectRunning || vm.IsBusy ? "SerialTabWaitingStyle" :
                vm.IsConnected ? "SerialTabConnectedStyle" : vm.PortFaulted ? "SerialTabFaultStyle" : "SerialTabIdleStyle";
            if (previousStyle != style)
            {
                previousStyle = style;
                dot.Style = (Style)Application.Current.Resources[style];
            }
            var status = vm.FileLoggingStatus;
            if (previousStatus != status)
            {
                previousStatus = status;
                var indicator = LogIndicator(status);
                logging.Text = indicator.Label;
                logging.Style = (Style)Application.Current.Resources[indicator.Style];
            }
            var compactSave = status == "ON" && header.MaxWidth < 150;
            saveIcon.Visibility = compactSave ? Visibility.Visible : Visibility.Collapsed;
            logging.Visibility = compactSave || logging.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var label = vm.TabLabel;
            var windowTitle = $"{label} - Serial Monitor";
            if (ReferenceEquals(_active, view) && Title != windowTitle) Title = windowTitle;
            var unread = total - seen;
            var title = $"{label} · {vm.ConnectionStateText}" + (logging.Text.Length > 0 ? " · " + logging.Text : "") +
                (unread > 0 ? UiText.Format("UnreadTabEvents", " · {0:N0} new events", unread) : "");
            if (title == previousTitle) return;
            previousTitle = title;
            var aliasText = vm.SerialTab!.Alias;
            alias.Text = string.IsNullOrEmpty(vm.TabPort) ? label :
                string.IsNullOrEmpty(aliasText) ? "" : aliasText + " ·";
            port.Text = vm.TabPort;
            port.Margin = new Thickness(alias.Text.Length > 0 && port.Text.Length > 0 ? 4 : 0, 0, 0, 0);
            events.Text = unread > 999 ? "999+" : unread > 0 ? $"+{unread}" : "";
            events.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
            AppToolTipService.SetToolTip(item, title);
            AutomationProperties.SetName(item, title);
        }
        IConnectionTab tabPage = view;
        tabPage.RefreshHeader = Update;
        vm.PropertyChanged += HeaderChanged;
        void HeaderChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(vm.SelectedActualPortName) or nameof(vm.ConnectionStateText)
                or nameof(vm.IsConnected) or nameof(vm.FileLoggingMainStatusText) or nameof(vm.IsAutoReconnectRunning)
                or nameof(vm.OpeningSerialPort)
                or nameof(vm.IsBusy) or nameof(vm.TabEventTotal)) Update();
        }
        AttachPage(tabPage, item, header, () => vm.PropertyChanged -= HeaderChanged,
            () => RenameAsync(view), () => Duplicate(view));
        return view;
    }

    private void AttachPage(IConnectionTab view, TabViewItem item, Grid header, Action unsubscribe,
        Func<Task> renameTab, Action duplicate)
    {
        view.RefreshHeader();
        Microsoft.UI.Xaml.Input.DoubleTappedEventHandler rename = async (_, e) =>
        {
            e.Handled = true;
            await renameTab();
        };
        header.DoubleTapped += rename;
        var menu = new MenuFlyout();
        void ActionItem(string label, Action action)
        {
            var option = new MenuFlyoutItem { Text = label };
            option.Click += (_, _) => action();
            menu.Items.Add(option);
        }
        ActionItem("탭 이름 변경", async () => await renameTab());
        ActionItem("탭 복제", duplicate);
        ActionItem(UiText.Get("SerialTabSettingsLabel", "Tab settings"), async () => { Select(view); await view.ShowTabSettingsAsync(); });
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
            unsubscribe();
            AppToolTipService.SetToolTip(item, null);
            header.DoubleTapped -= rename;
            item.RemoveHandler(UIElement.PointerPressedEvent, close);
            view.RefreshHeader = static () => { };
            view.ReleaseHeader = static () => { };
        };
        _items.Add(view, item);
        view.SetTabVisibility(false);
        _pages.Children.Add(view.Page);
        _strip.TabItems.Add(item);
        SizeHeaders();
    }

    private bool Blocked => _closing || _active?.HasDialog == true;
    private void AddNew()
    {
        if (!Blocked) CreateTab(_group.NewTab());
    }

    private void Duplicate(MainWindow source)
    {
        if (Blocked || !source.Model.TabReady || source.Model.ResetPending) return;
        var copy = source.Model.SnapshotTab();
        copy.PrepareDuplicate();
        CreateTab(copy);
    }

    private async void CreateTab(SerialTabSettings draft)
    {
        if (Blocked || _active is not { } current) return;
        try { await ConfigureNewAsync(current, draft); }
        catch (Exception ex) { Report(ex); }
    }

    private async Task OpenSerialAsync(SerialTabSettings draft, bool connect)
    {
        var view = OpenTab(draft);
        if (!connect) return;
        var port = draft.Serial.PortName;
        var revision = view.Model.ConnectionRevision;
        await view.Model.RefreshPortsAsync();
        if (ReferenceEquals(_active, view) && !Blocked && revision == view.Model.ConnectionRevision &&
            view.Model.SerialConfiguration == SerialPortConfiguration.FromSettings(draft.Serial) &&
            view.Model.SelectedRxDisplayMode == draft.Display.RxDisplayMode)
            view.ConnectConfiguredPort(port);
    }

    private void Reopen()
    {
        if (Blocked || _closed.Last is not { } saved) return;
        _closed.RemoveLast();
        if (saved.Value.Serial is { } serial) OpenTab(serial);
        else if (saved.Value.Ssh is { } ssh) OpenSsh(ssh, null);
    }

    private MainWindow OpenTab(SerialTabSettings settings)
    {
        var view = AddPage(settings);
        Select(view);
        _group.Rebalance();
        return view;
    }

    private void UpdateOrder()
    {
        if (_strip.TabItems.Count != _items.Count) return;
        var order = _strip.TabItems.Cast<TabViewItem>().Select(item => item.Tag).OfType<MainWindow>().Select(v => v.Model).ToArray();
        _group.Tabs.Clear();
        _group.Tabs.AddRange(order);
    }

    internal void ApplyTheme(MainWindow view, ElementTheme theme)
    {
        if (ReferenceEquals(_active, view)) _layout.RequestedTheme = theme;
    }

    private void Select(IConnectionTab view)
    {
        if (ReferenceEquals(_active, view) || !_items.TryGetValue(view, out var item)) return;
        _active?.RefreshHeader();
        _active?.SetTabVisibility(false);
        _active = view;
        var serial = view as MainWindow;
        _group.Active = serial?.Model;
        _selected(serial);
        _strip.SelectedItem = item;
        view.SetTabVisibility(true);
        if (serial is not null) ApplyTheme(serial, serial.Content is FrameworkElement root ? root.RequestedTheme : ElementTheme.Default);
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

    internal void TerminalTabCommand(IConnectionTab source, string? action)
    {
        if (source != _active) return;
        if (action == "next") Cycle(false);
        if (action == "previous") Cycle(true);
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
            view.Model.SerialTab.Alias = PortAliasService.NormalizeAlias(input.Text);
            ((IConnectionTab)view).RefreshHeader();
        }
        catch (ArgumentException) { view.Model.ReportDialogError("한 줄로 된 이름을 입력하세요."); }
    }

    private async Task<bool> ConfirmAsync(string title, object content, string accept)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _layout.XamlRoot, RequestedTheme = _layout.RequestedTheme, Title = title, Content = content,
            PrimaryButtonText = accept, CloseButtonText = "취소", DefaultButton = content is TextBox ? ContentDialogButton.Primary : ContentDialogButton.Close
        };
        return _active is not null && await _active.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmCloseAsync(IEnumerable<IConnectionTab> targets)
    {
        var lines = targets.Select(t => (t.TabLabel, Jobs: t.ActiveJobs()))
            .Where(t => t.Jobs.Count > 0).Select(t => $"{t.TabLabel}  ·  {string.Join(", ", t.Jobs)}").ToList();
        if (lines.Count == 0) return true;
        var message = string.Join("\n", lines) + "\n\n작업과 연결을 중지합니다. 기록 중인 파일은 남은 로그를 저장하고 닫습니다.";
        return await ConfirmAsync("작업을 중지하고 닫을까요?", message, "중지하고 닫기");
    }

    private async Task CloseTabAsync(IConnectionTab view)
    {
        if (Blocked || !_items.ContainsKey(view)) return;
        if (_items.Count == 1) { await ShutdownWindowAsync(); return; }
        _closing = true;
        try
        {
            if (!await ConfirmCloseAsync(new[] { view })) return;
            var serial = view as MainWindow;
            var settings = serial?.Model.SnapshotTab();
            var wasActive = view == _active;
            _strip.IsEnabled = false;
            await view.ShutdownTabAsync();
            view.ReleaseHeader();
            if (serial is not null) _group.Detach(serial.Model);
            var index = _strip.TabItems.IndexOf(_items[view]);
            var item = _items[view];
            _strip.TabItems.RemoveAt(index);
            item.Tag = null;
            item.Header = null;
            item.ContextFlyout = null;
            _pages.Children.Remove(view.Page);
            _items.Remove(view);
            if (view is SshTab) RefreshSshHeaders();
            SizeHeaders();
            if (wasActive)
            {
                _active = null;
                Select((IConnectionTab)((TabViewItem)_strip.TabItems[Math.Min(index, _items.Count - 1)]).Tag);
            }
            _closed.AddLast(new ClosedTab(settings, (view as SshTab)?.Profile));
            if (_closed.Count > 10) _closed.RemoveFirst();
            if (_active is not null) _strip.SelectedItem = _items[_active];
            if (serial is null) return;
            var failure = new[] { serial.Model.ShutdownFileFlushError, serial.Model.ShutdownDisconnectError,
                serial.Model.ShutdownProfileSaveError }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (failure is not null) _active?.ReportError($"[{view.TabLabel}] {failure}");
            serial.UnloadTab();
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
            if (_group.ExitSaveError is not null) await ResolveExitSaveFailureAsync();
            await ReleaseEnvironmentAsync();
            foreach (var view in _items.Keys) view.ReleaseHeader();
            _allowClose = true;
            UnregisterNotifications();
            DispatcherQueue.TryEnqueue(Close);
        }
        catch (Exception ex) { Report(ex); }
        finally { _closing = false; }
    }

    private async Task ResolveExitSaveFailureAsync()
    {
        _strip.IsEnabled = false;
        _layout.IsHitTestVisible = true;
        AppWindow.Show();
        while (_group.ExitSaveError is { } error)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = _layout.XamlRoot,
                RequestedTheme = _layout.RequestedTheme,
                Title = UiText.Get("TabExitFailed", "Couldn’t save tab settings"),
                Content = UiText.Get("TabExitMessage", "Connections are closed. Exiting now will discard changes since the last save.")
                    + Environment.NewLine + Environment.NewLine + error,
                PrimaryButtonText = _group.CanRetryExitSave ? UiText.Get("TabExitRetry", "Retry save") : "",
                SecondaryButtonText = UiText.Get("TabExitDiscard", "Exit without saving"),
                DefaultButton = _group.CanRetryExitSave ? ContentDialogButton.Primary : ContentDialogButton.None
            };
            // Escape must not silently discard the only remaining snapshot.
            dialog.Closing += (_, args) => args.Cancel = args.Result == ContentDialogResult.None;
            if (await dialog.ShowAsync() == ContentDialogResult.Secondary) break;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await _group.RetryExitSaveAsync(timeout.Token);
        }
    }

    private void Report(Exception ex)
    {
        RuntimeDiagnostics.RecordError("SerialTabWindow", ex);
        _active?.ReportError(ex.Message);
    }

    private async Task<CoreWebView2Environment> CreateWebEnvironmentAsync(TaskCompletionSource exited)
    {
        var storage = RuntimeInstanceStorage.Current;
        if (!_webViewDirectoryReady)
        {
            await storage.PrepareWebViewDirectoryAsync(CancellationToken.None);
            _webViewDirectoryReady = true;
        }
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, storage.WebViewUserDataFolder,
            new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess = true });
        if (!string.Equals(System.IO.Path.GetFullPath(environment.UserDataFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar),
            storage.WebViewUserDataFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("WebView2 did not use this instance's isolated user data folder.");
        environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
        return environment;
    }

    private async Task ReleaseEnvironmentAsync()
    {
        try
        {
            if (_environment is not null) await _browserExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException) { }
        try { await RuntimeInstanceStorage.Current.ReleaseWebViewDirectoryAsync(_browserExited.Task.IsCompleted)
            .WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Tabs.WebViewCleanup", ex); }
    }
}

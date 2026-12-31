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
    private readonly Dictionary<IConnectionTab, TabViewItem> _items = [];
    private readonly LinkedList<ClosedTab> _closed = new();
    private readonly Action<MainWindow?> _selected;
    private SerialTabGroup _group = null!;
    private IConnectionTab? _active;
    private bool _closing, _allowClose, _building;
    private Task<CoreWebView2Environment>? _environment;
    private TaskCompletionSource _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _webViewDirectoryReady;
    internal UiResponsivenessMonitor Responsiveness { get; }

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
        InitializeWorkspace();
        Content = _layout;
        AppWindow.Resize(new SizeInt32(1200, 800));
        AppWindow.Closing += WindowClosing;
        _layout.PreviewKeyDown += OnShortcut;
        RegisterNotifications();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Responsiveness = UiResponsivenessMonitor.Start(DispatcherQueue, stamp => RequestWindowWake(handle, stamp));
        Closed += (_, _) =>
        {
            TerminalAccess?.Dispose();
            Responsiveness.Dispose();
        };
    }

    internal async Task OpenAsync()
    {
        var service = AppContext.TryGetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", out var temporary) && temporary
            ? new ProfileService { DefaultProfilePath = System.IO.Path.Combine(RuntimeInstanceStorage.Current.DiagnosticsDirectory, "tabs.json") }
            : new ProfileService();
        var profile = await service.LoadAsync(service.DefaultProfilePath, CancellationToken.None);
        _group = new SerialTabGroup(service, profile) { CaptureLayout = () => _workspace.Save(ProfileId) };
        _sshProfiles = new(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(service.DefaultProfilePath)!, "ssh"));
        Shells = new(System.IO.Path.GetDirectoryName(service.DefaultProfilePath)!);
        TerminalAccess = new(TerminalPolicy, RuntimeInstanceStorage.Current.AutomationRoot);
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

        foreach (var tab in tabs) AddPage(tab);
        _workspace.Select(_items.Keys.OfType<MainWindow>().FirstOrDefault(v => v.Model.SerialTab!.Id == profile.SelectedSerialTabId)
            ?? _items.Keys.First());
        _workspace.Restore(profile.TabLayout, ProfileId);
        RefreshWorkspace();
        _group.Rebalance();
    }

    private static string LogStatusLabel(string status) => status switch
    {
        "ON" => UiText.Get("TabLogSaving", "Saving"),
        "WAITING" => UiText.Get("TabLogWaiting", "Pending"),
        "STARTING" => UiText.Get("TabLogStarting", "Starting"),
        "PAUSED" => UiText.Get("TabLogPaused", "Paused"),
        "STOPPING" => UiText.Get("TabLogStopping", "Stopping"),
        "WARN" => UiText.Get("TabLogWarning", "Log warning"),
        "FAULT" => UiText.Get("TabLogError", "Log error"),
        _ => ""
    };

    private static TabViewItem ConnectionTabItem(IConnectionTab view) => new()
    {
        Tag = view, IsClosable = true,
        // Ctrl+Tab still moves keyboard focus. The selected tab already has its own fill and edge.
        UseSystemFocusVisuals = false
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
        var logging = new FontIcon { Name = "TabLogStatus", Style = (Style)Application.Current.Resources["SerialTabRecordingStyle"] };
        // Only the optional alias may be ellipsized. Keep the port and status visible.
        var header = new Grid();
        foreach (var element in new FrameworkElement[] { dot, alias, port, logging })
        {
            Grid.SetColumn(element, header.ColumnDefinitions.Count);
            header.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = element == alias ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            });
            header.Children.Add(element);
        }
        item.Header = header;
        string? previousTitle = null;
        string? previousStyle = null;
        string? previousStatus = null;
        var logLabel = "";
        void Update()
        {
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
                logLabel = LogStatusLabel(status);
                logging.Visibility = status == "ON" ? Visibility.Visible : Visibility.Collapsed;
            }
            var label = vm.TabLabel;
            var windowTitle = $"{label} - Serial Monitor";
            if (ReferenceEquals(_active, view) && Title != windowTitle) Title = windowTitle;
            var title = $"{label} · {vm.ConnectionStateText}" + (logLabel.Length > 0 ? " · " + logLabel : "");
            if (title == previousTitle) return;
            previousTitle = title;
            var aliasText = vm.SerialTab!.Alias;
            alias.Text = string.IsNullOrEmpty(vm.TabPort) ? label :
                string.IsNullOrEmpty(aliasText) ? "" : aliasText + " ·";
            port.Text = vm.TabPort;
            view.UpdateTxDestination();
            alias.Margin = new Thickness(0, 0, alias.Text.Length > 0 && port.Text.Length > 0 ? 4 : 0, 0);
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
                or nameof(vm.OpeningSerialPort) or nameof(vm.IsBusy)) Update();
        }
        AttachPage(tabPage, item, () => vm.PropertyChanged -= HeaderChanged,
            () => RenameAsync(view), () => Duplicate(view));
        return view;
    }

    private void AttachPage(IConnectionTab view, TabViewItem item, Action unsubscribe,
        Func<Task>? renameTab, Action? duplicate)
    {
        view.RefreshHeader();
        var detachInput = BindGroupInput(view, item);
        var menu = new MenuFlyout();
        void ActionItem(string label, Action action)
        {
            var option = new MenuFlyoutItem { Text = label };
            option.Click += (_, _) => action();
            menu.Items.Add(option);
        }
        AddGroupMenu(menu, view);
        if (view is RemoteEditorTab editor)
        {
            var folder = EditorFolderAction(editor);
            menu.Opening += (_, _) => folder.IsEnabled = CanOpenFolder(editor);
            menu.Items.Add(folder);
        }
        if (renameTab is not null) ActionItem("탭 이름 변경", async () => await renameTab());
        if (duplicate is not null) ActionItem("탭 복제", duplicate);
        if (view is not RemoteEditorTab)
            ActionItem(SettingsLabel(view), async () => { Select(view); await view.ShowTabSettingsAsync(); });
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
        var captionToken = item.RegisterPropertyChangedCallback(AutomationProperties.NameProperty, (_, _) =>
        {
            foreach (var bar in Headers)
                if (bar.Pane?.Selected == view && bar.Compact.Visibility == Visibility.Visible && _items.ContainsKey(view))
                    SetCompactCaption(bar, view);
        });
        view.ReleaseHeader = () =>
        {
            item.UnregisterPropertyChangedCallback(AutomationProperties.NameProperty, captionToken);
            unsubscribe();
            AppToolTipService.SetToolTip(item, null);
            detachInput();
            item.RemoveHandler(UIElement.PointerPressedEvent, close);
            view.RefreshHeader = static () => { };
            view.ReleaseHeader = static () => { };
        };
        _items.Add(view, item);
        view.SetTabState(false, false);
        _pages.Children.Add(view.Page);
        _workspace.Add(view);
    }

    private bool Blocked => _closing || _items.Keys.Any(tab => tab.HasDialog);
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
        else if (saved.Value.Local is { } local) OpenLocal(local, false);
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
        var order = _workspace.Panes.SelectMany(p => p.Tabs).OfType<MainWindow>().Select(v => v.Model).ToArray();
        _group.Tabs.Clear();
        _group.Tabs.AddRange(order);
    }

    internal void ApplyTheme(MainWindow view, ElementTheme theme)
    {
        if (ReferenceEquals(_active, view)) _layout.RequestedTheme = theme;
    }

    private static string SettingsLabel(IConnectionTab view) => view is SshTab ?
        UiText.Get("SshSettings", "SSH settings") : UiText.Get("SerialTabSettingsLabel", "Tab settings");

    private void Select(IConnectionTab view)
    {
        if (_building || !_items.ContainsKey(view) || _active == view) return;
        // Add/close/move already changed the workspace before selection.
        // Only a plain switch in a settled serial strip can reuse its layout.
        var previous = _active as MainWindow;
        var switchOnly = previous is not null && view is MainWindow &&
            ReferenceEquals(_workspace.Active, previous) && _bars.Count == 1 &&
            ReferenceEquals(_bars[0].Pane?.Selected, previous) && _bars[0].Strip.TabItems.Count == _items.Count;
        _workspace.Select(view);
        RefreshWorkspaceCore(switchOnly ? previous : null);
    }

    internal void Cycle(bool previous)
    {
        if (Blocked || _active is null || _workspace.Find(_active) is not { } pane) return;
        var next = InspectorTabNavigation.Move(pane.Tabs.IndexOf(_active), pane.Tabs.Count, previous);
        if (next >= 0)
        {
            Select(pane.Tabs[next]);
            FocusActiveTab();
        }
    }

    private void OnShortcut(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (Blocked || e.Handled) return;
        if (_gesture is not null && AppShortcuts.Matches(AppShortcutAction.EditorCancel, e.Key))
        {
            e.Handled = true;
            EndGesture(true);
            return;
        }
        // Opening a file or disabling a busy control can leave focus on
        // the tab strip. Escape only cancels the active analysis tab.
        if (_active is LogAnalysisTab analysis && AppShortcuts.Matches(AppShortcutAction.EditorCancel, e.Key) &&
            analysis.TryCancelWork())
        {
            e.Handled = true;
            return;
        }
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
        var input = new TextBox { Text = view.Model.SerialTab!.Alias, MaxLength = 64, PlaceholderText = "예: 메인보드",
            Style = (Style)Application.Current.Resources["CompactFormTextBoxStyle"] };
        var field = CompactForm.Row(UiText.Get("DialogName", "Name"), input, shortLabel: true);
        if (!await ConfirmAsync("탭 이름 변경", field, "적용")) return;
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
            PrimaryButtonText = accept, CloseButtonText = "취소", DefaultButton = ContentDialogButton.Primary
        };
        return _active is not null && await _active.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ConfirmCloseAsync(IEnumerable<IConnectionTab> targets)
    {
        var unsaved = new List<string>();
        foreach (var editor in targets.OfType<RemoteEditorTab>())
        {
            if (editor.Busy)
            {
                _active?.ReportError(UiText.Get("SftpEditorBusy", "Wait for the current SFTP operation to finish."));
                return false;
            }
            if (await editor.HasChangesAsync()) unsaved.Add(editor.TabLabel);
        }
        if (unsaved.Count != 0)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = _layout.XamlRoot, RequestedTheme = _layout.RequestedTheme,
                Title = UiText.Get("SftpDiscardTitle", "Discard unsaved changes?"),
                Content = string.Join("\n", unsaved),
                PrimaryButtonText = UiText.Get("SftpDiscard", "Discard changes"),
                CloseButtonText = UiText.Get("DialogCancel", "Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (_active is null || await _active.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return false;
        }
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
        var wasActive = _active == view;
        _closing = true;
        try
        {
            if (!await ConfirmCloseAsync(new[] { view })) return;
            var serial = view as MainWindow;
            var settings = serial?.Model.SnapshotTab();
            EnableStrips(false);
            await view.ShutdownTabAsync();
            view.ReleaseHeader();
            if (serial is not null)
            {
                serial.SetSplitPresentation(null, false);
                _group.Detach(serial.Model);
            }
            var item = _items[view];
            _workspace.Remove(view);
            _pages.Children.Remove(view.Page);
            _items.Remove(view);
            RefreshWorkspace();
            item.Tag = null;
            item.Header = null;
            item.ContextFlyout = null;
            if (view is LogAnalysisTab) return; // A closed analysis owns no restorable connection profile.
            if (view is SshTab) RefreshSshHeaders();
            if (view is not RemoteEditorTab)
                _closed.AddLast(new ClosedTab(settings, (view as SshTab)?.Profile, (view as LocalTerminalTab)?.Profile));
            if (_closed.Count > 10) _closed.RemoveFirst();
            if (serial is null) return;
            var failure = new[] { serial.Model.ShutdownFileFlushError, serial.Model.ShutdownDisconnectError,
                serial.Model.ShutdownProfileSaveError }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (failure is not null) _active?.ReportError($"[{view.TabLabel}] {failure}");
            serial.UnloadTab();
        }
        catch (Exception ex) { Report(ex); }
        finally
        {
            EnableStrips(true);
            _closing = false;
            ArrangeWorkspace();
            if (wasActive && !_items.ContainsKey(view)) FocusActiveTab();
        }
    }

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        await ShutdownWindowAsync();
    }

    private Task ShutdownWindowAsync()
    {
        if (Blocked || _allowClose) return Task.CompletedTask;
        if (!Responsiveness.DispatchStalled || _procedure is null) return ShutdownCoreAsync(false);
        _exitContext ??= new(WinRT.Interop.WindowNative.GetWindowHandle(this), DispatcherQueue);
        return _exitContext.Start(() => ShutdownCoreAsync(true));
    }

    private async Task ShutdownCoreAsync(bool native)
    {
        _closing = true;
        try
        {
            if (native)
            {
                if (!ConfirmStalledClose()) return;
            }
            else if (!await ConfirmCloseAsync(_items.Keys)) return;
            if (!await FinishTerminalSaveAsync(native)) return;
            UpdateOrder();
            _group.BeginExit();
            _layout.IsHitTestVisible = false;
            AppWindow.Hide();
            await Task.WhenAll(_items.Keys.Select(t => t.ShutdownTabAsync()));
            if (_group.ExitSaveError is not null)
            {
                if (native) await ResolveStalledSaveAsync();
                else await ResolveExitSaveFailureAsync();
            }
            await ReleaseEnvironmentAsync();
            foreach (var view in _items.Keys) view.ReleaseHeader();
            // Leave the original close notification before calling Close again.
            if (native) await Task.Yield();
            _allowClose = true;
            UnregisterNotifications();
            if (native) Close();
            else DispatcherQueue.TryEnqueue(Close);
        }
        catch (Exception ex) { Report(ex); }
        finally { _closing = false; }
    }

    private async Task<bool> FinishTerminalSaveAsync(bool native)
    {
        if (TerminalAccess is null) return true;
        try { await TerminalAccess.Pending.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex) { RuntimeDiagnostics.RecordError("Terminal.SaveAccess", ex); }
        if (native || TerminalAccess.Pending.IsCompletedSuccessfully && !TerminalAccess.SaveFailed) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = _layout.XamlRoot, RequestedTheme = _layout.RequestedTheme,
            Title = UiText.Get("TerminalSaveFailed", "Permission save failed"),
            Content = UiText.Get("TerminalSaveExit", "Closing now may restore the previous permissions on restart."),
            PrimaryButtonText = UiText.Get("TabExitDiscard", "Exit without saving"),
            CloseButtonText = UiText.Get("ReviewCancel", "Cancel"), DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ResolveExitSaveFailureAsync()
    {
        EnableStrips(false);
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

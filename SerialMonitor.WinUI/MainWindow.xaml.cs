using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow : UserControl
{
    private const int LogRestoreOverlayLineThreshold = 1_000;
    private const int XtermFullRenderTransportMaxChars = 256 * 1024;
    private const int XtermLiveAppendMaxLines = 2_000;
    private const int XtermLiveAppendMaxChars = 256 * 1024;
    private const int XtermLiveSharedBufferMinChars = 8 * 1024;
    // Short deltas use the live message format. Larger ones are packed
    // directly from the original batches into a bounded restore buffer.
    private const int XtermRestoreBatchMaxChars = 30 * 1024;
    private const int XtermBackpressureHighLines = 5_000;
    private const int XtermBackpressureLowLines = 1_000;
    private const long XtermBackpressureHighChars = 8L * 1024 * 1024;
    private const long XtermBackpressureLowChars = 2L * 1024 * 1024;
    private const long XtermSuspendedBatchMaxChars = 32L * 1024 * 1024;
    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmUseImmersiveDarkMode = 20;
    private static readonly TimeSpan XtermScriptExecutionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan XtermLiveAppendAckTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan XtermSearchTimeout = TimeSpan.FromSeconds(5);
    private static readonly string BundledCuteBackgroundPath =
        Path.Combine(AppContext.BaseDirectory, "Assets", "FunBackgrounds", "default_cute_bg.jpg");
    private static readonly string AppIconPath =
        Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon", "SerialMonitor.ico");

    private MainViewModel _viewModel;
    private (CommandSequence Sequence, CommandSequenceStep Step, int OriginalIndex)? _sequenceStepDrag;
    private readonly Task _xtermInitializationTask;
    private readonly SerialTabWindow _host;
    private bool _backgroundTab;
    private bool _tabVisible = true;
    internal MainViewModel Model => _viewModel;
    public AppWindow AppWindow => _host.AppWindow;
    internal bool HasDialog => _dialogGate?.IsActive == true;
    private readonly WindowsTrayNotifier _trayNotifier = new();
    private readonly Microsoft.UI.System.ThemeSettings _themeSettings;
    private readonly Windows.UI.ViewManagement.UISettings _motionSettings = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _eventPopupTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _trayIconTimer;
    private readonly SemaphoreSlim _xtermAppendGate = new(1, 1);
    private readonly ClipboardCopySession _logCopy = new();
    private readonly CancellationTokenSource _xtermSearchCancellation = new();
    private readonly LatestRequestAsyncOperation<XtermSearchRequest> _xtermSearchOperation;
    private readonly LatestRequestAsyncOperation<bool> _txScrollOperation;
    private readonly object _xtermLiveAppendQueueGate = new();
    private readonly LinkedList<(LogTextBatch Batch, long Generation)> _xtermLiveAppendQueue = new();
    private readonly XtermClearBarrier _xtermClearBarrier = new();
    private readonly XtermBackgroundBridge _xtermBackground = new();
    private XtermBackgroundLayout? _lastObservedBackgroundLayout;
    private bool _backgroundLayoutSyncQueued;
    private bool _backgroundLayoutSyncPending;
    private readonly object _xtermAppendAckGate = new();
    private readonly Dictionary<long, TaskCompletionSource<bool>> _xtermAppendAcknowledgements = new();
    private bool _xtermLiveAppendPumpRunning;
    private bool _xtermAppendRecoveryPending;
    private bool _xtermAppendRecoveryRetryQueued;
    private int _xtermAppendRecoveryRetryCount;
    private long _pendingLiveXtermCharacters;
    private LogRestoreProgress? _logRestoreProgress;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _logRestoreProgressTimer;
    private bool _updatingLogRestoreProgress;
    private long _nextXtermAppendRequestId;
    private long _lastHiddenXtermRequestId;
    private int _pendingLiveXtermLines;
    private bool _isXtermReady;
    private readonly TerminalSetting<int> _scrollbackSetting = new();
    private readonly TerminalSetting<(string Family, int Size)> _fontSetting = new();
    private bool _searchResultScrollQueued;
    private bool _xtermFitDispatchQueued;
    private LatestRequestAsyncOperation<bool>? _xtermFitOperation;
    private bool _closeAllowed;
    private bool _closeCleanupStarted;
    private bool _isWindowMinimized;
    private bool _isVisualAppendSuspendedForMinimize;
    private bool _xtermNeedsFullRerenderAfterRestore;
    private bool _restoreRerenderQueued;
    private string? _pendingDeltaCatchUpReason;
    private int _restoreRerenderRetryCount;
    private string _pendingXtermFullRerenderReason = "full re-render";
    private long _xtermSyncedThroughDisplayedLineCount;
    private long _xtermRenderGeneration;
    private readonly object _suspendedXtermBatchGate = new();
    private readonly Queue<LogTextBatch> _suspendedXtermBatches = new();
    private int _suspendedXtermLineCount;
    private long _suspendedXtermCharacterCount;
    private bool _suspendedXtermClearRequested;
    private readonly object _fullXtermRerenderGate = new();
    private bool _fullXtermRerenderQueued;
    private bool _fullXtermRerenderRunning;
    private bool _fullXtermRerenderRequestedWhileRunning;
    private bool _queuedFullXtermRerenderIsRestore;
    private string _queuedFullXtermRerenderReason = "full re-render";
    private bool _xtermFullRerenderDeferredForBackpressure;
    private string _deferredXtermFullRerenderReason = "full re-render";
    private long _fullXtermRerenderGeneration;
    private bool? _lastAppliedCuteBackgroundEnabled;
    private string? _lastAppliedCuteBackgroundPath;
    private string? _lastAppliedCuteBackgroundCustomPath;
    private string? _lastAppliedCuteBackgroundSource;
    private double? _lastAppliedCuteBackgroundOpacity;
    private string? _cachedCuteBackgroundPath;
    private readonly BackgroundPathChecks _backgroundChecks = new();
    private CancellationTokenSource? _backgroundCheck;
    private BitmapImage? _cachedCuteBackgroundImage;
    private sealed record XtermScrollState(bool Ok, int ViewportY, int BaseY, int Rows, bool AtBottom);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        nint windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint type);

    [DllImport("user32.dll")]
    internal static extern uint GetDoubleClickTime();

    private bool IsClosingOrClosed => _closeCleanupStarted || _closeAllowed;

    private readonly SerialMonitor.WinUI.ViewModels.UpdateViewModel _updates = UpdatePreview.CreateViewModel();

    internal MainWindow(SerialTabWindow host, SerialTabGroup group, SerialTabSettings tab)
    {
        _host = host;
        using var creation = host.Responsiveness.Track(UiActivity.CreateTab);
        using (host.Responsiveness.Track(UiActivity.LoadXaml)) InitializeComponent();
        InitializeInspectorForms();
        Root.PreviewKeyDown += Root_PreviewSavedCommandKeyDown;
        UpdateAboutPanel.DataContext = _updates;
        UpdateStatusButton.DataContext = _updates;
#if DEBUG
        if (Environment.GetCommandLineArgs().Any(a => a.StartsWith("--update-preview=", StringComparison.Ordinal)))
            _host.Title = "Serial Monitor - Update preview";
#endif
        _xtermSearchOperation = new LatestRequestAsyncOperation<XtermSearchRequest>(
            SearchXtermAsync,
            _xtermSearchCancellation.Token);
        // Preserve the UI context and retain only one follow-up scroll during TX bursts.
        // ScrollXtermToBottomAsync handles errors and skips work while closing/minimized.
        _txScrollOperation = new LatestRequestAsyncOperation<bool>(
            (_, _) => ScrollXtermToBottomAsync("TX sent"),
            CancellationToken.None);
        _themeSettings = Microsoft.UI.System.ThemeSettings.CreateForWindowId(AppWindow.Id);
#if !DEBUG
        InspectorTabView.TabItems.Remove(TestTabViewItem);
#endif
        ApplyAppIcon();

        var dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _eventPopupTimer = dispatcherQueue.CreateTimer();
        _eventPopupTimer.Interval = TimeSpan.FromSeconds(8);
        _eventPopupTimer.Tick += OnEventPopupTimerTick;
        _trayIconTimer = dispatcherQueue.CreateTimer();
        _trayIconTimer.Interval = TimeSpan.FromSeconds(12);
        _trayIconTimer.Tick += OnTrayIconTimerTick;
        _viewModel = new MainViewModel(
            new SerialService(),
            new LogPipeline(new EncodingDecoder(), new LineParser()),
            new FileLogWriter(),
            new EventDetector { CaptureEventDetails = false },
            new SerialBridgeService(),
            new BridgeLogProcessor(),
            group.Profiles,
            dispatcherQueue);
        _viewModel.UiMonitor = host.Responsiveness;
        group.Attach(_viewModel, tab);
        ((Views.PluginGuideView)PluginTabViewItem.Content).AttachSerialTab(this, host);

        _viewModel.ConfirmProfileResetAsync = ConfirmProfileResetAsync;
        _viewModel.PromptQuickCommandAsync = ShowQuickVariablesAsync;
        _viewModel.ShowQuickCommandErrorAsync = ShowQuickCommandErrorAsync;
        Root.DataContext = _viewModel;
        InitializeLogNavigationUi();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Log.TextBatchAppended += OnLogTextBatchAppended;
        _viewModel.Log.TextCleared += OnLogTextCleared;
        _viewModel.Log.TextRebuilt += OnLogTextRebuilt;
        _viewModel.XtermSearchRequested += OnXtermSearchRequested;
        _viewModel.CaptureTerminalSearchContentAsync = CaptureXtermDirectSearchAsync;
        _viewModel.ConnectFailureDialogRequested += OnConnectFailureDialogRequested;
        _viewModel.EventNotificationRequested += OnEventNotificationRequested;
        _viewModel.TxSent += OnTxSent;
        _viewModel.ViewPauseDrainRequested += DrainXtermForViewPauseAsync;
        Root.ActualThemeChanged += OnRootActualThemeChanged;
        _themeSettings.Changed += OnThemeSettingsChanged;
        ApplyTitleBarTheme();
        ApplyXtermDefaultBackgroundColor();
        UpdateCuteBackgroundImage();
        _xtermInitializationTask = InitializeXtermWebViewAsync();

        _ = _viewModel.InitializeAsync();
    }

    private void ApplyAppIcon()
    {
        try
        {
            if (File.Exists(AppIconPath))
            {
                AppWindow.SetIcon(AppIconPath);
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.ApplyAppIcon", ex);
        }
    }

    internal void SetTabState(bool visible, bool active)
    {
        if (_tabVisible == visible && _backgroundTab == !active) return;
        _tabVisible = visible;
        _backgroundTab = !active;
        if (!active)
        {
            _logCopy.Cancel();
            _logMenu?.Hide();
            CancelHexSelection();
            CancelQuickVariables();
        }
        if (ProtocolTabViewItem.Content is Views.ProtocolView protocol) protocol.SetPageActive(active && !_isWindowMinimized);
        UpdateEventStatisticsVisibility();
        if (!active) InterruptInspectorInteraction();
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateWindowMinimizedState(IsAppWindowCurrentlyMinimized());
        if (active) ApplyTitleBarTheme();
    }

    internal async Task ShutdownTabAsync()
    {
        if (_closeCleanupStarted)
        {
            return;
        }

        _closeCleanupStarted = true;
        CancelQuickVariables();
        if (SearchJumpFlyout is { IsOpen: true } picker) picker.Hide();
        if (PluginTabViewItem.Content is Views.PluginGuideView guide) guide.StopDisplayTimers();
        if (ProtocolTabViewItem.Content is Views.ProtocolView protocol) protocol.SetPageActive(false);
        _logCopy.Cancel();
        _logMenu?.Hide();
        _backgroundCheck?.Cancel();
        CancelInspectorDockDrag();
        FinishInspectorResize(InspectorResizeHandle, releasePointerCapture: true);
        if (_sequenceResultsWindow is { } resultsWindow)
            HideWindowForShutdown(resultsWindow.AppWindow);
        DisableShutdownInput(Root);
        // In split view these controls are hosted outside Root until the tab is removed.
        if (_splitMode)
        {
            DisableShutdownInput(InspectorPanel);
            DisableShutdownInput(StatusFooter);
        }
        UpdateLogNavigationActivity();
        _xtermSearchCancellation.Cancel();
        CancelPendingXtermAppendAcknowledgements();
        await ShutdownAndCloseAsync();
    }

    private static void HideWindowForShutdown(AppWindow window)
    {
        try { window.Hide(); }
        catch (Exception ex)
        {
            // A visibility failure must not skip saving logs or releasing ports.
            RuntimeDiagnostics.RecordError("MainWindow.HideWindowForShutdown", ex);
        }
    }

    private static void DisableShutdownInput(DependencyObject element)
    {
        if (element is Control control) control.IsEnabled = false;
        else
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                DisableShutdownInput(VisualTreeHelper.GetChild(element, i));
    }

    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            await Task.WhenAll(((Views.PluginGuideView)PluginTabViewItem.Content).StopSharingAsync(),
                _viewModel.ShutdownAsync(TimeSpan.FromSeconds(8)), FlushInspectorLayoutAsync());
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.ShutdownAndCloseAsync", ex);
        }

        try
        {
            await _viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.ShutdownAndCloseAsync.Dispose", ex);
        }
        finally
        {
            await CloseXtermWebViewAsync();
            await RuntimeDiagnostics.FlushAsync(TimeSpan.FromSeconds(1));
            _closeAllowed = true;
            ReleaseTab();
        }
    }

    internal void OnWindowStateChanged(bool minimized, WindowActivationState? activation)
    {
        if (IsClosingOrClosed) return;
        if (activation == WindowActivationState.Deactivated) InterruptInspectorInteraction();
        UpdateWindowMinimizedState(!_tabVisible || minimized);
        if (activation.HasValue && !_isWindowMinimized &&
            !_xtermNeedsFullRerenderAfterRestore &&
            !HasSuspendedXtermWork())
        {
            _viewModel.RecordWindowActivationRerenderSuppressed();
        }
    }

    private bool IsAppWindowCurrentlyMinimized()
    {
        return !_tabVisible || AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized;
    }

    private void UpdateWindowMinimizedState(bool isMinimized)
    {
        if (_isWindowMinimized == isMinimized)
        {
            return;
        }

        using var work = UiWorkScope.Start();
        _isWindowMinimized = isMinimized;
        if (ProtocolTabViewItem.Content is Views.ProtocolView protocol)
            protocol.SetPageActive(!_backgroundTab && !isMinimized);
        _isVisualAppendSuspendedForMinimize = isMinimized;
        // A frame requested before/during minimization may resume much later.
        _lastHiddenXtermRequestId = Interlocked.Read(ref _nextXtermAppendRequestId);
        UpdateLogNavigationActivity();
        _viewModel.RecordWindowMinimizeState(isMinimized);
        _viewModel.SetVisualAppendSuspendedForMinimize(isMinimized);

        if (isMinimized)
        {
            _restoreRerenderRetryCount = 0;
            _viewModel.RecordRenderedSequenceState(
                _xtermSyncedThroughDisplayedLineCount,
                _viewModel.Log.DisplayedLineCount - _xtermSyncedThroughDisplayedLineCount);
            return;
        }

        // Hidden settings can change without a pending restore or any new RX.
        _ = SyncXtermFontAsync();
        _ = SyncXtermScrollbackSizeAsync();

        if (_xtermNeedsFullRerenderAfterRestore)
        {
            QueueXtermFullRerenderAfterRestore(_pendingXtermFullRerenderReason);
            return;
        }

        QueueXtermDeltaCatchUpAfterRestore("window restored");
    }

    private void ReleaseTab()
    {
        _logCopy.Cancel();
        _inspectorLayoutLifetime.Cancel();
        ReleaseTimer(ref _terminalOutputTimer, OnTerminalOutputTick);
        _sequenceResultsWindow?.Close();
        DisposeLogNavigationUi();
        _updates.Dispose();
        ReleaseTimer(ref _logRestoreProgressTimer, OnLogRestoreProgressTick);
        LogRestoreSpin.Stop();
        LogRestoreSlide.Stop();
        _logRestoreProgress = null;
        _xtermSearchCancellation.Cancel();
        CancelPendingXtermAppendAcknowledgements();
        Root.ActualThemeChanged -= OnRootActualThemeChanged;
        Root.PreviewKeyDown -= Root_PreviewSavedCommandKeyDown;
        Root.LayoutUpdated -= BackgroundLayout_Updated;
        _themeSettings.Changed -= OnThemeSettingsChanged;
        _viewModel.ConfirmProfileResetAsync = null;
        _viewModel.PromptQuickCommandAsync = null;
        _viewModel.ShowQuickCommandErrorAsync = null;
        _viewModel.Log.TextBatchAppended -= OnLogTextBatchAppended;
        _viewModel.Log.TextCleared -= OnLogTextCleared;
        _viewModel.Log.TextRebuilt -= OnLogTextRebuilt;
        _viewModel.XtermSearchRequested -= OnXtermSearchRequested;
        _viewModel.CaptureTerminalSearchContentAsync = null;
        _viewModel.ConnectFailureDialogRequested -= OnConnectFailureDialogRequested;
        _viewModel.EventNotificationRequested -= OnEventNotificationRequested;
        _viewModel.TxSent -= OnTxSent;
        _viewModel.ViewPauseDrainRequested -= DrainXtermForViewPauseAsync;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        ReleaseTimer(ref _eventPopupTimer, OnEventPopupTimerTick);
        ReleaseTimer(ref _trayIconTimer, OnTrayIconTimerTick);
        _trayNotifier.Dispose();
    }

    private static void ReleaseTimer(ref Microsoft.UI.Dispatching.DispatcherQueueTimer? timer,
        Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> handler)
    {
        if (timer is null) return;
        timer.Stop();
        timer.Tick -= handler;
        timer = null;
    }

    internal void UnloadTab()
    {
        // Use the XAML compiler's unload path to disconnect named elements as well
        // as the visual tree. Only individual tab closes need this final step.
        Bindings.StopTracking();
        Root.DataContext = null;
        ClearSuspendedXtermBatches();
        lock (_xtermLiveAppendQueueGate) _xtermLiveAppendQueue.Clear();
        _cachedCuteBackgroundImage = null;
        UnloadObject(Root);
        // Native XAML can keep a detached control alive. Its disposed session,
        // including the retained log, must not share that lifetime.
        _viewModel = null!;
    }

    private void OnEventNotificationRequested(object? sender, EventNotificationRequest request)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        if (request.PlaySound)
        {
            MessageBeep(0x00000030);
        }

        if (request.ShowTray)
        {
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_host);
            if (_trayIconTimer is not null &&
                _trayNotifier.Show(windowHandle, $"[{_viewModel.TabLabel}] {request.Title}", request.Message))
            {
                _trayIconTimer.Stop();
                _trayIconTimer.Start();
            }
        }

        if (request.ShowPopup && _eventPopupTimer is not null)
        {
            EventNotificationInfoBar.Title = request.Title;
            EventNotificationInfoBar.Message = request.Message;
            EventNotificationInfoBar.IsOpen = true;
            _eventPopupTimer.Stop();
            _eventPopupTimer.Start();
        }
    }

    private void OnEventPopupTimerTick(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        if (!IsClosingOrClosed) EventNotificationInfoBar.IsOpen = false;
    }

    private void OnTrayIconTimerTick(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        sender.Stop();
        _trayNotifier.Hide();
    }

    private void CancelPendingXtermAppendAcknowledgements()
    {
        TaskCompletionSource<bool>[] pending;
        lock (_xtermAppendAckGate)
        {
            pending = _xtermAppendAcknowledgements.Values.ToArray();
            _xtermAppendAcknowledgements.Clear();
        }

        foreach (var acknowledgement in pending)
        {
            acknowledgement.TrySetCanceled();
        }
    }

    private async void PortComboBox_DropDownOpened(object? sender, object args)
    {
        try
        {
            await _viewModel.RefreshPortsAsync();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.PortComboBox_DropDownOpened", ex);
        }
    }

    private async void ConnectionButton_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        if (_viewModel.IsAutoReconnectRunning)
        {
            if (_viewModel.ToggleConnectionCommand.CanExecute(null))
            {
                _viewModel.ToggleConnectionCommand.Execute(null);
            }

            return;
        }

        if (!_viewModel.IsConnected)
        {
            await ShowTabSettingsAsync();
            return;
        }

        if (!_viewModel.ConfirmBeforeDisconnect)
        {
            _viewModel.RecordDisconnectConfirmationResult("skipped");
            ExecuteDisconnectCommand();
            return;
        }

        bool confirmed;
        try
        {
            confirmed = await ShowDisconnectConfirmationAsync();
        }
        catch (Exception ex)
        {
            _viewModel.RecordDisconnectConfirmationError($"Disconnect confirmation failed: {ex.Message}");
            return;
        }

        if (!confirmed)
        {
            return;
        }

        ExecuteDisconnectCommand();
    }

    private async void Root_Loaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Root_Loaded;
        _ = _updates.InitializeAsync();
        await Task.WhenAll(_viewModel.InitializeAsync(), InitializeInspectorLayoutAsync());
        if (IsClosingOrClosed) return;
        ApplySelectedTheme();
        ApplyTitleBarTheme();
        ApplyXtermDefaultBackgroundColor();
        UpdateSequenceStateVisuals();
        UpdateFileLoggingActionColor();
        ApplyInspectorLayout();
        ArrangeToolbar();
        UpdateToolbarScrollButtons(LogToolbarScrollViewer);
        UpdateToolbarScrollButtons(TxToolbarScrollViewer);
        UpdateToolbarScrollButtons(QuickToolbarScrollViewer);
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
    {
        if (IsClosingOrClosed) return;
        ApplyTitleBarTheme();
        UpdateConnectionStateColor();
        UpdateFileLoggingActionColor();
        ApplyXtermDefaultBackgroundColor();
        _ = SyncXtermColorSchemeAsync();
        UpdateSequenceStateVisuals();
    }

    private void ApplySelectedTheme()
    {
        Root.RequestedTheme = _viewModel.SelectedAppTheme switch
        {
            AppTheme.Dark => ElementTheme.Dark,
            AppTheme.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };
        _host.ApplyTheme(this, Root.RequestedTheme);
        ApplyTitleBarTheme();
        ApplyXtermDefaultBackgroundColor();
        _ = SyncXtermColorSchemeAsync();
    }

    private string XtermColorScheme => Root.ActualTheme == ElementTheme.Light ? "light" : "dark";

    // Closing WebView2 cancels outstanding scripts. Late completions can run
    // after UnloadTab has released the view model.
    private void ReportXtermLayoutError(string message)
    {
        if (!IsClosingOrClosed) _viewModel.RecordXtermLayoutError(message);
    }

    private async Task<bool> SyncXtermColorSchemeAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed)
        {
            return false;
        }

        try
        {
            // Apply the resolved window theme directly to this page. Profile
            // preferences can affect every WebView that shares that profile.
            var colorSchemeJson = JsonSerializer.Serialize(XtermColorScheme);
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetColorScheme && window.serialMonitorSetColorScheme({colorSchemeJson});");
            if (TryParseScriptBoolean(result) == true)
            {
                return true;
            }

            ReportXtermLayoutError("xterm color scheme update was rejected.");
            return false;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm color scheme update failed: {ex.Message}");
            return false;
        }
    }

    private void OnThemeSettingsChanged(Microsoft.UI.System.ThemeSettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(ApplyTitleBarTheme);
    }

    private void ApplyTitleBarTheme()
    {
        if (IsClosingOrClosed) return;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                // Even assigning the same value can repaint the non-client area
                // synchronously. Read the window's current state (shared across
                // tabs) so real theme, contrast and background changes still apply.
                var bar = AppWindow.TitleBar;
                var contrast = _themeSettings.HighContrast;
                var theme = contrast
                    ? TitleBarTheme.UseDefaultAppMode
                    : Root.ActualTheme == ElementTheme.Dark
                        ? TitleBarTheme.Dark
                        : TitleBarTheme.Light;
                if (bar.PreferredTheme != theme) bar.PreferredTheme = theme;
                var color = !contrast ? (Root.Background as SolidColorBrush)?.Color : null;
                if (!Nullable.Equals(bar.BackgroundColor, color)) bar.BackgroundColor = color;
                var transparent = _host.ExtendsContentIntoTitleBar && !contrast;
                var button = transparent ? Microsoft.UI.Colors.Transparent : color;
                Windows.UI.Color? inactive = transparent ? Microsoft.UI.Colors.Transparent : null;
                if (!Nullable.Equals(bar.ButtonBackgroundColor, button)) bar.ButtonBackgroundColor = button;
                if (!Nullable.Equals(bar.ButtonInactiveBackgroundColor, inactive)) bar.ButtonInactiveBackgroundColor = inactive;
                return;
            }

            ApplyLegacyTitleBarTheme();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.ApplyTitleBarTheme", ex);
        }
    }

    private void ApplyXtermDefaultBackgroundColor()
    {
        if (XtermLogSurface.Background is SolidColorBrush backgroundBrush)
        {
            XtermLogWebView.DefaultBackgroundColor = backgroundBrush.Color;
        }
    }

    private void ApplyLegacyTitleBarTheme()
    {
        var useDarkMode = !_themeSettings.HighContrast &&
            Root.ActualTheme == ElementTheme.Dark
            ? 1
            : 0;
        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_host);
        var attributeSize = Marshal.SizeOf<int>();
        var result = DwmSetWindowAttribute(
            windowHandle,
            DwmUseImmersiveDarkMode,
            ref useDarkMode,
            attributeSize);

        if (result != 0)
        {
            _ = DwmSetWindowAttribute(
                windowHandle,
                DwmUseImmersiveDarkModeBefore20H1,
                ref useDarkMode,
                attributeSize);
        }
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_splitMode) ArrangeToolbar();
        ApplyInspectorLayout();
    }

    private void ToolbarScrollBackButton_Click(object sender, RoutedEventArgs args)
    {
        ScrollToolbar(sender as Button, -1);
    }

    private void VisibleLogFilterFlyout_Opening(object sender, object args)
    {
        _viewModel.BeginVisibleLogFilterEdit();
    }

    private void VisibleLogFilterFlyout_Closed(object sender, object args)
    {
        _viewModel.CancelVisibleLogFilterEdit();
    }

    private async void ApplyVisibleLogFilterButton_Click(object sender, RoutedEventArgs args)
    {
        var applyTask = _viewModel.ApplyVisibleLogFilterEditAsync();
        VisibleLogFilterFlyout.Hide();
        await applyTask;
    }

    private void CancelVisibleLogFilterButton_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.CancelVisibleLogFilterEdit();
        VisibleLogFilterFlyout.Hide();
    }

    private void ToolbarScrollForwardButton_Click(object sender, RoutedEventArgs args)
    {
        ScrollToolbar(sender as Button, 1);
    }

    private void HorizontalToolbarScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            UpdateToolbarScrollButtons(scrollViewer);
        }
    }

    private void HorizontalToolbarScrollViewer_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            UpdateToolbarScrollButtons(scrollViewer);
        }
    }

    private void QuickCommandPanel_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateToolbarScrollButtons(QuickToolbarScrollViewer);
    }

    private void ScrollToolbar(Button? sourceButton, int direction)
    {
        var scrollViewer = sourceButton switch
        {
            _ when ReferenceEquals(sourceButton, ConnectionToolbarScrollBackButton) ||
                   ReferenceEquals(sourceButton, ConnectionToolbarScrollForwardButton) => ConnectionToolbarScrollViewer,
            _ when ReferenceEquals(sourceButton, LogToolbarScrollBackButton) ||
                   ReferenceEquals(sourceButton, LogToolbarScrollForwardButton) => LogToolbarScrollViewer,
            _ when ReferenceEquals(sourceButton, TxToolbarScrollBackButton) ||
                   ReferenceEquals(sourceButton, TxToolbarScrollForwardButton) => TxToolbarScrollViewer,
            _ when ReferenceEquals(sourceButton, QuickToolbarScrollBackButton) ||
                   ReferenceEquals(sourceButton, QuickToolbarScrollForwardButton) => QuickToolbarScrollViewer,
            _ when ReferenceEquals(sourceButton, FooterBack) || ReferenceEquals(sourceButton, FooterForward) => FooterScrollViewer,
            _ => null
        };

        if (scrollViewer is null)
        {
            return;
        }

        var step = Math.Max(120, scrollViewer.ViewportWidth * 0.65);
        var targetOffset = Math.Clamp(
            scrollViewer.HorizontalOffset + (direction * step),
            0,
            scrollViewer.ScrollableWidth);
        scrollViewer.ChangeView(targetOffset, null, null, disableAnimation: true);
    }

    private void UpdateToolbarScrollButtons(ScrollViewer scrollViewer)
    {
        Button backButton;
        Button forwardButton;
        if (ReferenceEquals(scrollViewer, ConnectionToolbarScrollViewer))
        {
            backButton = ConnectionToolbarScrollBackButton;
            forwardButton = ConnectionToolbarScrollForwardButton;
        }
        else if (ReferenceEquals(scrollViewer, LogToolbarScrollViewer))
        {
            backButton = LogToolbarScrollBackButton;
            forwardButton = LogToolbarScrollForwardButton;
        }
        else if (ReferenceEquals(scrollViewer, TxToolbarScrollViewer))
        {
            backButton = TxToolbarScrollBackButton;
            forwardButton = TxToolbarScrollForwardButton;
        }
        else if (ReferenceEquals(scrollViewer, QuickToolbarScrollViewer))
        {
            backButton = QuickToolbarScrollBackButton;
            forwardButton = QuickToolbarScrollForwardButton;
        }
        else if (ReferenceEquals(scrollViewer, FooterScrollViewer))
        {
            backButton = FooterBack;
            forwardButton = FooterForward;
        }
        else
        {
            return;
        }

        var reservedButtonWidth = backButton.Visibility == Visibility.Visible
            ? backButton.ActualWidth + forwardButton.ActualWidth
            : 0;
        var hasOverflow = scrollViewer.ScrollableWidth > reservedButtonWidth + 0.5;
        var visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
        backButton.Visibility = visibility;
        forwardButton.Visibility = visibility;
        if (!hasOverflow && scrollViewer.HorizontalOffset > 0.5)
        {
            scrollViewer.ChangeView(0, null, null, disableAnimation: true);
        }

        backButton.IsEnabled = hasOverflow && scrollViewer.HorizontalOffset > 0.5;
        forwardButton.IsEnabled = hasOverflow &&
                                  scrollViewer.HorizontalOffset < scrollViewer.ScrollableWidth - 0.5;
    }

    private void ExecuteDisconnectCommand()
    {
        if (_viewModel.DisconnectCommand.CanExecute(null))
        {
            _viewModel.DisconnectCommand.Execute(null);
        }
    }

    private async Task<bool> ConfirmProfileResetAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("ProfileResetTitle", "Reset profile?"),
            Content = UiText.Get("ProfileResetBody",
                "Back up current settings, rules, saved commands and sequences, then apply defaults. Save to keep the reset. Load or exit to return to the saved profile."),
            PrimaryButtonText = UiText.Get("ProfileResetAction", "Back up and reset"),
            CloseButtonText = UiText.Get("ProfileResetCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await ShowWindowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<bool> ShowDisconnectConfirmationAsync()
    {
        _viewModel.RecordDisconnectConfirmationResult("shown");

        var dontAskAgainBox = new CheckBox
        {
            Content = UiText.Get("DisconnectSkip", "Don't ask again"),
            IsChecked = false
        };
        AppToolTipService.SetToolTip(
            dontAskAgainBox,
            UiText.Get(
                "DisconnectDontAskAgainToolTip",
                "Turn off manual disconnect confirmation."));

        var panel = CreateDialogPanel();
        panel.Children.Add(new TextBlock
        {
            Text = UiText.Get(
                "DisconnectConfirmationMessage",
                "The serial connection is currently active. Disconnect now?"),
            TextWrapping = TextWrapping.WrapWholeWords
        });
        panel.Children.Add(dontAskAgainBox);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("DisconnectConfirmationTitle", "Disconnect serial port?"),
            Content = panel,
            PrimaryButtonText = UiText.Get("ActionDisconnect", "Disconnect"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await ShowWindowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            _viewModel.RecordDisconnectConfirmationResult("canceled");
            return false;
        }

        if (dontAskAgainBox.IsChecked == true)
        {
            _viewModel.ConfirmBeforeDisconnect = false;
        }

        _viewModel.RecordDisconnectConfirmationResult("confirmed");
        return true;
    }

    private async void OnConnectFailureDialogRequested(object? sender, ConnectFailureDialogRequest request)
    {
        try
        {
            await ShowConnectFailureDialogAsync(request);
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.OnConnectFailureDialogRequested", ex);
        }
    }

    private async Task ShowConnectFailureDialogAsync(ConnectFailureDialogRequest request)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("ConnectFailureTitle", "Failed to connect"),
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new TextBlock
                {
                    Text = request.Message,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    IsTextSelectionEnabled = true,
                    MaxWidth = 420
                }
            },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close
        };

        await ShowWindowDialogAsync(dialog);
    }

    private void OnLogTextBatchAppended(object? sender, LogTextBatch batch)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => RouteLiveXtermBatch(batch));
            return;
        }

        RouteLiveXtermBatch(batch);
    }

    private void RouteLiveXtermBatch(LogTextBatch batch)
    {
        if (IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0) return;
        // A new WebView cannot acknowledge writes yet. Keep its first lines in
        // the same bounded queue as a background tab until navigation completes.

        var route = XtermAppendRoutingPolicy.GetRoute(
            batch.EndDisplayedLineCount,
            Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount),
            !_isXtermReady || IsXtermVisualAppendSuspended() || _pendingDeltaCatchUpReason is not null,
            XtermRecoveryPolicy.WouldOverflow(
                Interlocked.Read(ref _pendingLiveXtermCharacters), batch.AppendedText.Length,
                Volatile.Read(ref _pendingLiveXtermLines), batch.LineCount, _viewModel.MaxVisibleLogLines),
            isPrefixTrimOnly: batch.IsPrefixTrimOnly);
        if (route == XtermAppendRoute.AlreadyCovered)
        {
            return;
        }

        if (route == XtermAppendRoute.Suspend)
        {
            EnqueueSuspendedXtermBatch(batch);
            return;
        }

        if (route == XtermAppendRoute.Defer)
        {
            if (!_xtermFullRerenderDeferredForBackpressure)
            {
                DeferFullXtermRerenderForBackpressure("live append skipped during xterm backlog");
            }

            return;
        }

        EnqueueLiveXtermBatch(batch);
    }

    private void EnqueueLiveXtermBatch(LogTextBatch batch)
    {
        _viewModel.RecordXtermAppendQueued(batch.AppendedText.Length);
        Interlocked.Add(ref _pendingLiveXtermCharacters, batch.AppendedText.Length);
        Interlocked.Add(ref _pendingLiveXtermLines, batch.LineCount);
        UpdateXtermAppendBackpressure();
        var startPump = false;
        lock (_xtermLiveAppendQueueGate)
        {
            var generation = Interlocked.Read(ref _xtermRenderGeneration);
            _xtermLiveAppendQueue.AddLast((batch, generation));
            if (_xtermClearBarrier.ShouldStartPump(
                _xtermLiveAppendPumpRunning,
                _xtermAppendRecoveryPending,
                _xtermLiveAppendQueue.Count))
            {
                _xtermLiveAppendPumpRunning = true;
                startPump = true;
            }
        }

        if (startPump)
        {
            _ = RunLiveXtermAppendPumpAsync();
        }
    }

    private async Task RunLiveXtermAppendPumpAsync()
    {
        try
        {
            while (!IsClosingOrClosed)
            {
                var queuedBatch = DequeueMergedLiveXtermBatch();
                if (queuedBatch is null)
                {
                    return;
                }

                try
                {
                    var appendCompleted = await AppendLogBatchToXtermAsync(
                        queuedBatch.Value.Batch,
                        queuedBatch.Value.Generation);
                    if (IsClosingOrClosed) return;
                    if (!appendCompleted)
                    {
                        BeginXtermAppendRecovery(queuedBatch.Value);
                        return;
                    }
                }
                finally
                {
                    if (!IsClosingOrClosed && !_xtermAppendRecoveryPending)
                    {
                        CompleteLiveXtermBatch(queuedBatch.Value.Batch);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordXtermAppendError($"xterm append pump failed: {ex.Message}");
            MarkXtermFullRerenderNeeded("xterm append pump failed");
        }
        finally
        {
            var restartPump = false;
            lock (_xtermLiveAppendQueueGate)
            {
                _xtermLiveAppendPumpRunning = false;
                if (!IsClosingOrClosed &&
                    _xtermClearBarrier.ShouldStartPump(
                        _xtermLiveAppendPumpRunning,
                        _xtermAppendRecoveryPending,
                        _xtermLiveAppendQueue.Count))
                {
                    _xtermLiveAppendPumpRunning = true;
                    restartPump = true;
                }
            }

            if (restartPump)
            {
                _ = RunLiveXtermAppendPumpAsync();
            }
            else if (_pendingDeltaCatchUpReason is not null)
            {
                _ = RestoreQueuedXtermDeltaAsync();
            }
        }
    }

    private (LogTextBatch Batch, long Generation)? DequeueMergedLiveXtermBatch()
    {
        lock (_xtermLiveAppendQueueGate)
        {
            if (_xtermClearBarrier.IsPending || _xtermLiveAppendQueue.Count == 0)
            {
                return null;
            }

            var firstNode = _xtermLiveAppendQueue.First!;
            var first = firstNode.Value;
            _xtermLiveAppendQueue.RemoveFirst();
            if (_xtermLiveAppendQueue.Count == 0 || first.Batch.IsPrefixTrimOnly)
                return (first.Batch, first.Generation);
            var builder = new StringBuilder(first.Batch.AppendedText);
            var lineCount = first.Batch.LineCount;
            var trimCharacterCount = first.Batch.TrimCharacterCount;
            var endDisplayedLineCount = first.Batch.EndDisplayedLineCount;
            var firstRetainedLineId = first.Batch.FirstRetainedLineId;

            while (_xtermLiveAppendQueue.Count > 0)
            {
                var next = _xtermLiveAppendQueue.First!.Value;
                if (next.Generation != first.Generation || next.Batch.IsPrefixTrimOnly ||
                    lineCount + next.Batch.LineCount > XtermLiveAppendMaxLines ||
                    builder.Length + next.Batch.AppendedText.Length > XtermLiveAppendMaxChars)
                {
                    break;
                }

                _xtermLiveAppendQueue.RemoveFirst();
                builder.Append(next.Batch.AppendedText);
                lineCount += next.Batch.LineCount;
                trimCharacterCount += next.Batch.TrimCharacterCount;
                endDisplayedLineCount = next.Batch.EndDisplayedLineCount;
                firstRetainedLineId = next.Batch.FirstRetainedLineId ?? firstRetainedLineId;
            }

            return (
                new LogTextBatch(builder.ToString(), trimCharacterCount, lineCount, endDisplayedLineCount, firstRetainedLineId),
                first.Generation);
        }
    }

    private void BeginXtermAppendRecovery((LogTextBatch Batch, long Generation) failedBatch)
    {
        lock (_xtermLiveAppendQueueGate)
        {
            _xtermAppendRecoveryPending = true;
            _xtermLiveAppendQueue.AddFirst(failedBatch);
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            _viewModel.SetXtermAppendBackpressure(true);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!IsClosingOrClosed) _viewModel.SetXtermAppendBackpressure(true);
            });
        }
        _viewModel.RecordXtermAppendError(
            "xterm append acknowledgement failed; rebuilding from the retained visible buffer.");
        QueueFullXtermRerender("xterm append acknowledgement recovery", debounce: false);
        QueueXtermAppendRecoveryRetry();
    }

    private void CompleteLiveXtermBatchesCoveredBySnapshot(long displayedLineCount)
    {
        var completed = new List<LogTextBatch>();
        var startPump = false;
        lock (_xtermLiveAppendQueueGate)
        {
            while (_xtermLiveAppendQueue.First is not null &&
                _xtermLiveAppendQueue.First.Value.Batch.EndDisplayedLineCount <= displayedLineCount &&
                !_xtermLiveAppendQueue.First.Value.Batch.IsPrefixTrimOnly)
            {
                completed.Add(_xtermLiveAppendQueue.First.Value.Batch);
                _xtermLiveAppendQueue.RemoveFirst();
            }

            _xtermAppendRecoveryPending = false;
            _xtermAppendRecoveryRetryQueued = false;
            _xtermAppendRecoveryRetryCount = 0;
            if (!IsClosingOrClosed &&
                _xtermClearBarrier.ShouldStartPump(
                    _xtermLiveAppendPumpRunning,
                    _xtermAppendRecoveryPending,
                    _xtermLiveAppendQueue.Count))
            {
                _xtermLiveAppendPumpRunning = true;
                startPump = true;
            }
        }

        foreach (var batch in completed)
        {
            CompleteLiveXtermBatch(batch);
        }

        if (startPump)
        {
            _ = RunLiveXtermAppendPumpAsync();
        }
    }

    private void QueueXtermAppendRecoveryRetry()
    {
        lock (_xtermLiveAppendQueueGate)
        {
            if (!XtermRecoveryPolicy.ShouldRetry(
                _xtermAppendRecoveryPending, _xtermAppendRecoveryRetryQueued,
                _fullXtermRerenderRunning, _fullXtermRerenderQueued, IsClosingOrClosed,
                _xtermAppendRecoveryRetryCount))
            {
                return;
            }

            _xtermAppendRecoveryRetryQueued = true;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(1_000);
            lock (_xtermLiveAppendQueueGate)
            {
                _xtermAppendRecoveryRetryQueued = false;
                if (!XtermRecoveryPolicy.ShouldRetry(
                    _xtermAppendRecoveryPending, false, _fullXtermRerenderRunning,
                    _fullXtermRerenderQueued, IsClosingOrClosed, _xtermAppendRecoveryRetryCount))
                {
                    return;
                }
            }

            _xtermAppendRecoveryRetryCount++;
            QueueFullXtermRerender("xterm append acknowledgement recovery retry", debounce: false);
        });
    }

    private void OnLogTextCleared(object? sender, EventArgs args)
    {
        _viewModel.IsTerminalDirectInputEnabled = false;
        if (IsClosingOrClosed)
        {
            return;
        }

        if (IsXtermVisualAppendSuspended())
        {
            MarkXtermClearNeededAfterRestore();
            return;
        }

        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(BeginXtermClear);
            return;
        }

        BeginXtermClear();
    }

    private void BeginXtermClear()
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        var clearedThroughDisplayedLineCount = _viewModel.Log.DisplayedLineCount;
        long clearGeneration;
        lock (_xtermLiveAppendQueueGate)
        {
            // Publish the clear boundary before advancing the generation. An old
            // batch that already left the host queue can then observe the new
            // generation only after its sequence is known to be covered by Clear.
            Interlocked.Exchange(
                ref _xtermSyncedThroughDisplayedLineCount,
                clearedThroughDisplayedLineCount);
            clearGeneration = Interlocked.Increment(ref _xtermRenderGeneration);
            _xtermClearBarrier.Begin(clearGeneration);
        }
        _xtermNeedsFullRerenderAfterRestore = false;
        _pendingXtermFullRerenderReason = "full re-render";
        _restoreRerenderRetryCount = 0;
        _viewModel.SetXtermNeedsFullRerenderAfterRestore(false);
        ClearSuspendedXtermBatches();
        _viewModel.RecordRenderedSequenceState(clearedThroughDisplayedLineCount, pendingDeltaLineCount: 0);
        _ = ClearXtermAsync(clearGeneration, clearedThroughDisplayedLineCount);
    }

    private void CompleteXtermClearBarrier(long clearGeneration)
    {
        var startPump = false;
        lock (_xtermLiveAppendQueueGate)
        {
            if (!_xtermClearBarrier.TryComplete(clearGeneration))
            {
                return;
            }

            if (!IsClosingOrClosed &&
                _xtermClearBarrier.ShouldStartPump(
                    _xtermLiveAppendPumpRunning,
                    _xtermAppendRecoveryPending,
                    _xtermLiveAppendQueue.Count))
            {
                _xtermLiveAppendPumpRunning = true;
                startPump = true;
            }
        }

        if (startPump)
        {
            _ = RunLiveXtermAppendPumpAsync();
        }

        lock (_fullXtermRerenderGate)
        {
            if (_fullXtermRerenderQueued && !_fullXtermRerenderRunning)
            {
                ScheduleQueuedFullXtermRerender(debounce: false);
            }
        }
    }

    private void OnLogTextRebuilt(object? sender, EventArgs args)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        if (IsXtermVisualAppendSuspended())
        {
            var rebuildReason = _viewModel.LastVisibleLogRebuildReason;
            if (ShouldForceFullRerenderWhileMinimized(rebuildReason))
            {
                MarkXtermFullRerenderNeeded(rebuildReason);
            }
            else
            {
                _viewModel.RecordRestoreFullRerenderSuppressed($"minimized rebuild ignored: {rebuildReason}");
            }

            return;
        }

        var reason = _viewModel.LastVisibleLogRebuildReason;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => QueueOrDeferVisibleLogRerender(reason));
            return;
        }

        QueueOrDeferVisibleLogRerender(reason);
    }

    private void QueueOrDeferVisibleLogRerender(string reason)
    {
        if (IsClosingOrClosed) return;
        if (_viewModel.IsXtermAppendBackpressureActive &&
            ShouldDeferFullRerenderForBackpressure(reason))
        {
            DeferFullXtermRerenderForBackpressure(reason);
            return;
        }

        QueueFullXtermRerender(reason);
    }

    private static bool ShouldDeferFullRerenderForBackpressure(string? reason)
    {
        return !string.IsNullOrWhiteSpace(reason) &&
            (reason.Contains("rule", StringComparison.OrdinalIgnoreCase) ||
             reason.Contains("filter", StringComparison.OrdinalIgnoreCase));
    }

    private void DeferFullXtermRerenderForBackpressure(string reason)
    {
        _xtermFullRerenderDeferredForBackpressure = true;
        _deferredXtermFullRerenderReason = MergeFullXtermRerenderReason(
            _deferredXtermFullRerenderReason,
            NormalizeFullXtermRerenderReason(reason));
        _viewModel.RecordXtermBackpressureFullRerenderDeferred();
    }

    private void QueueDeferredFullXtermRerenderAfterBackpressure()
    {
        if (!_xtermFullRerenderDeferredForBackpressure ||
            _viewModel.IsXtermAppendBackpressureActive ||
            IsClosingOrClosed)
        {
            return;
        }

        var reason = _deferredXtermFullRerenderReason;
        _xtermFullRerenderDeferredForBackpressure = false;
        _deferredXtermFullRerenderReason = "full re-render";
        QueueFullXtermRerender($"deferred after xterm backlog: {reason}");
    }

    private void OnXtermSearchRequested(object? sender, XtermSearchRequest request)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => QueueXtermSearch(request));
            return;
        }

        QueueXtermSearch(request);
    }

    private void OnTxSent(object? sender, EventArgs args)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnTxSent(sender, args));
            return;
        }

        if (!IsClosingOrClosed)
        {
            _ = _txScrollOperation.RunAsync(true);
        }
    }

    private void QueueXtermSearch(XtermSearchRequest request)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        _viewModel.RecordXtermSearchRequested();
        _ = _xtermSearchOperation.RunAsync(request);
    }

    private bool IsXtermVisualAppendSuspended()
    {
        return _isVisualAppendSuspendedForMinimize;
    }

    private void MarkXtermFullRerenderNeeded(string reason, int coalescedLineCount = 0, int coalescedCharacterCount = 0)
    {
        _xtermNeedsFullRerenderAfterRestore = true;
        _pendingXtermFullRerenderReason = string.IsNullOrWhiteSpace(reason)
            ? "full re-render"
            : reason.Trim();
        _viewModel.SetXtermNeedsFullRerenderAfterRestore(true);
        _viewModel.RecordMinimizedVisualAppendCoalesced(coalescedLineCount, coalescedCharacterCount);
        ClearSuspendedXtermBatches();
    }

    private void MarkXtermClearNeededAfterRestore()
    {
        Interlocked.Increment(ref _xtermRenderGeneration);
        lock (_suspendedXtermBatchGate)
        {
            _suspendedXtermBatches.Clear();
            _suspendedXtermLineCount = 0;
            _suspendedXtermCharacterCount = 0;
            _suspendedXtermClearRequested = true;
        }
        _viewModel.RecordSuspendedXtermQueueState(0, 0);

        _xtermSyncedThroughDisplayedLineCount = _viewModel.Log.DisplayedLineCount;
        _viewModel.RecordRenderedSequenceState(
            _xtermSyncedThroughDisplayedLineCount,
            pendingDeltaLineCount: 0);
    }

    private void EnqueueSuspendedXtermBatch(LogTextBatch batch)
    {
        if (!batch.IsPrefixTrimOnly && (batch.LineCount <= 0 || string.IsNullOrEmpty(batch.AppendedText)))
        {
            return;
        }

        if (_xtermNeedsFullRerenderAfterRestore)
        {
            var pendingAfterFullRender = Math.Max(0, batch.EndDisplayedLineCount - _xtermSyncedThroughDisplayedLineCount);
            _viewModel.RecordMinimizedVisualAppendCoalesced(batch.LineCount, batch.AppendedText.Length);
            _viewModel.RecordRenderedSequenceState(_xtermSyncedThroughDisplayedLineCount, pendingAfterFullRender);
            return;
        }

        var collapseToFullRerender = false;
        var pendingLines = 0;
        long pendingCharacters = 0;
        lock (_suspendedXtermBatchGate)
        {
            var nextLineCount = (long)_suspendedXtermLineCount + batch.LineCount;
            var nextCharacterCount = _suspendedXtermCharacterCount + batch.AppendedText.Length;
            // Prefix-only trims have no text or line cost. Bound their count too.
            if (_suspendedXtermBatches.Count >= _viewModel.MaxVisibleLogLines ||
                nextLineCount > _viewModel.MaxVisibleLogLines ||
                nextCharacterCount > XtermSuspendedBatchMaxChars)
            {
                _suspendedXtermBatches.Clear();
                _suspendedXtermLineCount = 0;
                _suspendedXtermCharacterCount = 0;
                collapseToFullRerender = true;
            }
            else
            {
                _suspendedXtermBatches.Enqueue(batch);
                _suspendedXtermLineCount = (int)nextLineCount;
                _suspendedXtermCharacterCount = nextCharacterCount;
                pendingLines = _suspendedXtermLineCount;
                pendingCharacters = _suspendedXtermCharacterCount;
            }
        }

        if (collapseToFullRerender)
        {
            const string reason = "minimized xterm delta exceeded visible-buffer bound";
            _viewModel.RecordSuspendedXtermQueueState(0, 0);
            _viewModel.RecordSuspendedXtermQueueCollapsed(reason);
            MarkXtermFullRerenderNeeded(reason, batch.LineCount, batch.AppendedText.Length);
            return;
        }

        _viewModel.RecordSuspendedXtermQueueState(pendingLines, pendingCharacters);

        var pendingDelta = Math.Max(0, batch.EndDisplayedLineCount - _xtermSyncedThroughDisplayedLineCount);
        _viewModel.RecordMinimizedVisualAppendCoalesced(batch.LineCount, batch.AppendedText.Length);
        _viewModel.RecordRenderedSequenceState(_xtermSyncedThroughDisplayedLineCount, pendingDelta);
    }

    private void ClearSuspendedXtermBatches()
    {
        lock (_suspendedXtermBatchGate)
        {
            _suspendedXtermBatches.Clear();
            _suspendedXtermLineCount = 0;
            _suspendedXtermCharacterCount = 0;
            _suspendedXtermClearRequested = false;
        }
        _viewModel.RecordSuspendedXtermQueueState(0, 0);
    }

    private (LogTextBatch[] Batches, bool ClearRequested, int LineCount, int CharacterCount) DrainSuspendedXtermBatches()
    {
        lock (_suspendedXtermBatchGate)
        {
            if (_suspendedXtermBatches.Count == 0 && !_suspendedXtermClearRequested)
            {
                return (Array.Empty<LogTextBatch>(), false, 0, 0);
            }

            // A live batch awaiting the gate when the tab hid can arrive
            // after a newer batch routed directly here. Preserve that order
            // across both transport paths without copying the whole backlog.
            var ordered = _suspendedXtermBatches.OrderBy(batch => batch.EndDisplayedLineCount);
            var batches = _suspendedXtermCharacterCount > XtermRestoreBatchMaxChars
                ? ordered.ToArray()
                : XtermLogTextBatchCoalescer.Coalesce(ordered, XtermLiveAppendMaxLines, XtermRestoreBatchMaxChars);
            _suspendedXtermBatches.Clear();
            var clearRequested = _suspendedXtermClearRequested;
            _suspendedXtermClearRequested = false;
            var lineCount = _suspendedXtermLineCount;
            var characterCount = (int)Math.Min(int.MaxValue, _suspendedXtermCharacterCount);
            _suspendedXtermLineCount = 0;
            _suspendedXtermCharacterCount = 0;
            _viewModel.RecordSuspendedXtermQueueState(0, 0);

            return (batches, clearRequested, lineCount, characterCount);
        }
    }

    private bool HasSuspendedXtermWork()
    {
        lock (_suspendedXtermBatchGate)
        {
            return _suspendedXtermClearRequested || _suspendedXtermBatches.Count > 0;
        }
    }

    private void QueueXtermFullRerenderAfterRestore(string reason)
    {
        if (_restoreRerenderQueued || IsClosingOrClosed)
        {
            return;
        }

        _restoreRerenderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _restoreRerenderQueued = false;
            if (IsClosingOrClosed ||
                _isVisualAppendSuspendedForMinimize ||
                _viewModel.IsLogRenderingPaused ||
                !_xtermNeedsFullRerenderAfterRestore)
            {
                return;
            }

            QueueFullXtermRerender(reason, isRestoreRender: true, debounce: false);
        });
    }

    private void QueueXtermDeltaCatchUpAfterRestore(string reason)
    {
        if (_pendingDeltaCatchUpReason is not null || IsClosingOrClosed || !HasSuspendedXtermWork())
        {
            return;
        }

        if (!_isXtermReady) return;

        // Let older live writes finish first. New arrivals join the bounded
        // suspended queue until the restore owns the append gate.
        _pendingDeltaCatchUpReason = reason;
        if (!_xtermLiveAppendPumpRunning)
            _ = RestoreQueuedXtermDeltaAsync();
    }

    private async Task RestoreQueuedXtermDeltaAsync()
    {
        await Task.Yield();
        await _xtermAppendGate.WaitAsync();
        try
        {
            if (_pendingDeltaCatchUpReason is not { } reason) return;
            _pendingDeltaCatchUpReason = null;
            // Even the first await (painting the overlay) must be ordered
            // before newer writes can advance the rendered sequence.
            await AppendSuspendedXtermDeltaAfterRestoreAsync(reason);
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordXtermAppendError($"restore delta append failed: {ex.Message}");
            MarkXtermFullRerenderNeeded("restore delta append failed");
        }
        finally
        {
            _xtermAppendGate.Release();
            // A rejected delta may already have been partly parsed. Rebuild
            // from retained history, never replay the uncertain write. The
            // visibility and clear checks run again on the dispatcher.
            if (_xtermNeedsFullRerenderAfterRestore && !IsXtermVisualAppendSuspended() && !IsClosingOrClosed)
                QueueXtermFullRerenderAfterRestore(_pendingXtermFullRerenderReason);
        }
    }

    private static bool ShouldShowLogRestoreOverlay(bool isFullRender, int lineCount)
    {
        return isFullRender || lineCount >= LogRestoreOverlayLineThreshold;
    }

    private async Task ShowLogRestoreOverlayAsync(string title)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queued = DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await ShowLogRestoreOverlayAsync(title);
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
            if (!queued)
            {
                completion.TrySetResult();
            }
            await completion.Task;
            return;
        }

        if (IsClosingOrClosed)
        {
            return;
        }

        _logRestoreProgress = new LogRestoreProgress(TimeProvider.System);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LogRestoreProgressBar, title);
        LogRestoreProgressBar.Value = 0;
        LogRestorePending.Visibility = Visibility.Visible;
        if (_logRestoreProgressTimer is null)
        {
            _logRestoreProgressTimer = DispatcherQueue.CreateTimer();
            _logRestoreProgressTimer.Interval = TimeSpan.FromMilliseconds(500);
            _logRestoreProgressTimer.Tick += OnLogRestoreProgressTick;
        }
        _logRestoreProgressTimer.Start();

        LogRestoreOverlay.Visibility = Visibility.Visible;
        if (_motionSettings.AnimationsEnabled)
        {
            LogRestoreSpin.Begin();
            LogRestoreSlide.Begin();
        }

        if (_isXtermReady)
        {
            try
            {
                // The next step awaits WebView2 queue state and the parser
                // yields between writes. Do not add a fixed delay per switch.
                await ExecuteXtermScriptAsync(
                    $"window.serialMonitorShowRestoreOverlay && window.serialMonitorShowRestoreOverlay({JsonSerializer.Serialize(title)});");
            }
            catch (Exception ex)
            {
                ReportXtermLayoutError($"xterm restore overlay show failed: {ex.Message}");
            }
        }
    }

    private async Task UpdateLogRestoreProgressAsync()
    {
        if (_updatingLogRestoreProgress || _logRestoreProgress is null || IsClosingOrClosed) return;
        _updatingLogRestoreProgress = true;
        try
        {
            var percent = _logRestoreProgress.Snapshot().Percent;
            // Keep the bar moving until the first chunk is acknowledged.
            if (percent is > 0 && LogRestorePending.Visibility == Visibility.Visible)
            {
                LogRestoreSlide.Stop();
                LogRestorePending.Visibility = Visibility.Collapsed;
            }
            LogRestoreProgressBar.Value = percent ?? 0;
            if (_isXtermReady)
            {
                await ExecuteXtermScriptAsync(
                    $"window.serialMonitorUpdateRestoreProgress && window.serialMonitorUpdateRestoreProgress({JsonSerializer.Serialize(percent)});");
            }
        }
        catch (Exception ex)
        {
            // Progress reporting must never cancel an otherwise healthy restore.
            ReportXtermLayoutError($"xterm restore progress update failed: {ex.Message}");
        }
        finally
        {
            _updatingLogRestoreProgress = false;
        }
    }

    private async Task HideLogRestoreOverlayAsync()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queued = DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await HideLogRestoreOverlayAsync();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });
            if (!queued)
            {
                completion.TrySetResult();
            }
            await completion.Task;
            return;
        }

        _logRestoreProgressTimer?.Stop();
        _logRestoreProgress = null;
        if (_isXtermReady)
        {
            try
            {
                await ExecuteXtermScriptAsync(
                    "window.serialMonitorHideRestoreOverlay && window.serialMonitorHideRestoreOverlay();");
            }
            catch (Exception ex)
            {
                ReportXtermLayoutError($"xterm restore overlay hide failed: {ex.Message}");
            }
        }
        if (!IsClosingOrClosed)
        {
            LogRestoreSpin.Stop();
            LogRestoreSlide.Stop();
            LogRestoreOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async Task AppendSuspendedXtermDeltaAfterRestoreAsync(string reason)
    {
        if (!_isXtermReady ||
            IsClosingOrClosed ||
            _isVisualAppendSuspendedForMinimize ||
            _viewModel.IsLogRenderingPaused)
        {
            return;
        }

        var restoreStartedAt = DateTimeOffset.Now;
        var restoreXtermGeneration = Interlocked.Read(ref _xtermRenderGeneration);
        var drained = DrainSuspendedXtermBatches();
        if (!drained.ClearRequested && drained.Batches.Length == 0)
        {
            _viewModel.RecordRestoreFullRerenderSuppressed("restore delta append; no pending visual delta");
            _viewModel.RecordRenderedSequenceState(
                _xtermSyncedThroughDisplayedLineCount,
                Math.Max(0, _viewModel.Log.DisplayedLineCount - _xtermSyncedThroughDisplayedLineCount));
            return;
        }

        // Avoid flashing the overlay on short restores.
        var showRestoreOverlay = (drained.LineCount > 2 * XtermLiveAppendMaxLines ||
            drained.CharacterCount > 2 * XtermLiveAppendMaxChars) &&
            ShouldShowLogRestoreOverlay(isFullRender: false, drained.LineCount);
        if (showRestoreOverlay)
        {
            await ShowLogRestoreOverlayAsync(UiText.Get("LogRestoreTitle", "Restoring log view"));
            if (IsClosingOrClosed) return;
        }

        _logRestoreProgress?.SetTotal(drained.CharacterCount);
        _viewModel.RecordRestoreFullRerenderSuppressed(
            string.IsNullOrWhiteSpace(reason) ? "restore delta append" : reason);
        _viewModel.RecordRestoreRenderStarted(
            "delta append",
            drained.LineCount,
            _xtermSyncedThroughDisplayedLineCount,
            Math.Max(0, _viewModel.Log.DisplayedLineCount - _xtermSyncedThroughDisplayedLineCount));

        try
        {
            if (restoreXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration))
            {
                return;
            }

            if (_isVisualAppendSuspendedForMinimize || _viewModel.IsLogRenderingPaused)
            {
                RequeueSuspendedXtermBatches(drained.Batches, drained.ClearRequested);
                return;
            }

            if (!await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(5)))
            {
                if (restoreXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration) || IsClosingOrClosed) return;
                if (IsXtermVisualAppendSuspended())
                    RequeueSuspendedXtermBatches(drained.Batches, drained.ClearRequested);
                else
                    MarkXtermFullRerenderNeeded("restore delta append queue did not become idle");
                return;
            }
            await SyncXtermScrollbackSizeAsync();

            if (IsClosingOrClosed || restoreXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration)) return;
            if (drained.ClearRequested)
            {
                // The clear boundary was captured when the tab was hidden.
                await ExecuteXtermScriptAsync("window.serialMonitorClear && window.serialMonitorClear();");
            }

            using var buffer = drained.CharacterCount > XtermRestoreBatchMaxChars
                ? new XtermRestoreBuffer(XtermLiveAppendMaxChars) : null;
            for (var index = 0; index < drained.Batches.Length; index++)
            {
                var batch = drained.Batches[index];
                if (IsClosingOrClosed) return;
                if (_isVisualAppendSuspendedForMinimize || _viewModel.IsLogRenderingPaused)
                {
                    RequeueSuspendedXtermBatches(
                        drained.Batches[index..],
                        clearRequested: false);
                    return;
                }

                if (batch.EndDisplayedLineCount <= _xtermSyncedThroughDisplayedLineCount && !batch.IsPrefixTrimOnly)
                {
                    _logRestoreProgress?.Advance(batch.AppendedText.Length);
                    continue;
                }

                var group = buffer?.Pack(drained.Batches.AsSpan(index), XtermLiveAppendMaxLines) ?? default;
                var length = group.Batches == 0 ? batch.AppendedText.Length : group.TextLength;
                _viewModel.RecordXtermAppendQueued(length);
                try
                {
                    var appendCompleted = group.Batches > 0
                        ? await PostRestoreBufferAsync(buffer!, restoreXtermGeneration, replace: false, group.Lines)
                        : await ExecuteXtermAppendChunksAsync(
                            SplitXtermBatch(batch.AppendedText, batch.FirstRetainedLineId),
                            autoScroll: false,
                            expectedGeneration: restoreXtermGeneration,
                            catchUp: true);
                    if (IsClosingOrClosed) return;
                    if (!appendCompleted)
                    {
                        if (restoreXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration))
                        {
                            return;
                        }

                        MarkXtermFullRerenderNeeded("restore delta append interrupted");
                        return;
                    }

                    if (group.Batches > 0) index += group.Batches - 1;
                    _logRestoreProgress?.Advance(length);
                    _xtermSyncedThroughDisplayedLineCount = XtermAppendRoutingPolicy.AdvanceSyncedThrough(
                        _xtermSyncedThroughDisplayedLineCount, drained.Batches[index].EndDisplayedLineCount);
                }
                finally
                {
                    if (!IsClosingOrClosed) _viewModel.RecordXtermAppendDequeued(length);
                }
            }

            if (!await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(30)))
            {
                // Every batch above has been acknowledged. Switching away
                // cancels the idle check, it does not invalidate those writes.
                if (!IsXtermVisualAppendSuspended() && !IsClosingOrClosed &&
                    restoreXtermGeneration == Interlocked.Read(ref _xtermRenderGeneration))
                    MarkXtermFullRerenderNeeded("restore delta append completion timed out");
                return;
            }

            if (IsClosingOrClosed || restoreXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration))
            {
                return;
            }

            if (_viewModel.IsEffectiveXtermAutoScrollEnabled)
            {
                await ScrollXtermToBottomAsync("Restore delta final scroll", onlyIfFollowing: true);
                if (IsClosingOrClosed) return;
            }

            var pendingDelta = Math.Max(0, _viewModel.Log.DisplayedLineCount - _xtermSyncedThroughDisplayedLineCount);
            _viewModel.RecordRenderedSequenceState(_xtermSyncedThroughDisplayedLineCount, pendingDelta);
            _viewModel.RecordRestoreRenderCompleted(
                drained.LineCount,
                DateTimeOffset.Now - restoreStartedAt,
                "delta append");
        }
        finally
        {
            if (showRestoreOverlay)
            {
                await HideLogRestoreOverlayAsync();
            }
        }
    }

    private void RequeueSuspendedXtermBatches(IReadOnlyList<LogTextBatch> batches, bool clearRequested)
    {
        var collapseToFullRerender = false;
        var pendingLines = 0;
        long pendingCharacters = 0;
        lock (_suspendedXtermBatchGate)
        {
            var existing = _suspendedXtermBatches.ToArray();
            _suspendedXtermBatches.Clear();
            _suspendedXtermLineCount = 0;
            _suspendedXtermCharacterCount = 0;

            if (clearRequested)
            {
                _suspendedXtermClearRequested = true;
            }

            foreach (var batch in batches)
            {
                _suspendedXtermBatches.Enqueue(batch);
                _suspendedXtermLineCount += batch.LineCount;
                _suspendedXtermCharacterCount += batch.AppendedText.Length;
            }

            foreach (var batch in existing)
            {
                _suspendedXtermBatches.Enqueue(batch);
                _suspendedXtermLineCount += batch.LineCount;
                _suspendedXtermCharacterCount += batch.AppendedText.Length;
            }

            if (_suspendedXtermBatches.Count > _viewModel.MaxVisibleLogLines ||
                _suspendedXtermLineCount > _viewModel.MaxVisibleLogLines ||
                _suspendedXtermCharacterCount > XtermSuspendedBatchMaxChars)
            {
                _suspendedXtermBatches.Clear();
                _suspendedXtermLineCount = 0;
                _suspendedXtermCharacterCount = 0;
                collapseToFullRerender = true;
            }
            else
            {
                pendingLines = _suspendedXtermLineCount;
                pendingCharacters = _suspendedXtermCharacterCount;
            }
        }

        _viewModel.RecordSuspendedXtermQueueState(pendingLines, pendingCharacters);
        if (collapseToFullRerender)
        {
            const string reason = "requeued xterm delta exceeded visible-buffer bound";
            _viewModel.RecordSuspendedXtermQueueCollapsed(reason);
            MarkXtermFullRerenderNeeded(reason);
        }
    }

    private void QueueFullXtermRerender(
        string reason,
        bool isRestoreRender = false,
        bool debounce = true)
    {
        if (IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0)
        {
            return;
        }

        var normalizedReason = NormalizeFullXtermRerenderReason(reason);
        if (!_isXtermReady)
        {
            if (HasSuspendedXtermWork() || _viewModel.Log.CurrentVisibleLineCount > 0)
                MarkXtermFullRerenderNeeded(normalizedReason);
            _viewModel.RecordFullXtermRerenderCanceled(
                normalizedReason,
                "xterm is not ready");
            return;
        }

        if (IsXtermVisualAppendSuspended())
        {
            MarkXtermFullRerenderNeeded(normalizedReason);
            _viewModel.RecordFullXtermRerenderCanceled(
                normalizedReason,
                "xterm visual append is suspended");
            return;
        }

        if (_viewModel.IsLogRenderingPaused)
        {
            MarkXtermFullRerenderNeeded(normalizedReason);
            _viewModel.RecordFullXtermRerenderCanceled(
                normalizedReason,
                "rendering is paused");
            return;
        }

        var shouldSchedule = false;
        lock (_fullXtermRerenderGate)
        {
            _viewModel.RecordFullXtermRerenderRequested(normalizedReason);

            if (_fullXtermRerenderRunning)
            {
                _fullXtermRerenderRequestedWhileRunning = true;
                _queuedFullXtermRerenderIsRestore |= isRestoreRender;
                _queuedFullXtermRerenderReason = MergeFullXtermRerenderReason(
                    _queuedFullXtermRerenderReason,
                    normalizedReason);
                _viewModel.RecordFullXtermRerenderCoalesced(normalizedReason);
                return;
            }

            if (_fullXtermRerenderQueued)
            {
                _queuedFullXtermRerenderIsRestore |= isRestoreRender;
                _queuedFullXtermRerenderReason = MergeFullXtermRerenderReason(
                    _queuedFullXtermRerenderReason,
                    normalizedReason);
                _viewModel.RecordFullXtermRerenderCoalesced(normalizedReason);
                return;
            }

            _fullXtermRerenderQueued = true;
            _queuedFullXtermRerenderIsRestore = isRestoreRender;
            _queuedFullXtermRerenderReason = normalizedReason;
            shouldSchedule = true;
        }

        if (shouldSchedule)
        {
            ScheduleQueuedFullXtermRerender(debounce);
        }
    }

    private void ScheduleQueuedFullXtermRerender(bool debounce)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (debounce)
            {
                await Task.Delay(75);
            }

            await DrainQueuedFullXtermRerenderAsync();
        });
    }

    private async Task DrainQueuedFullXtermRerenderAsync()
    {
        if (_xtermClearBarrier.IsPending)
        {
            return;
        }

        string reason;
        bool isRestoreRender;
        lock (_fullXtermRerenderGate)
        {
            if (!_fullXtermRerenderQueued || _fullXtermRerenderRunning)
            {
                return;
            }

            _fullXtermRerenderQueued = false;
            _fullXtermRerenderRunning = true;
            reason = _queuedFullXtermRerenderReason;
            isRestoreRender = _queuedFullXtermRerenderIsRestore;
            _queuedFullXtermRerenderReason = "full re-render";
            _queuedFullXtermRerenderIsRestore = false;
        }

        var renderGeneration = Interlocked.Increment(ref _fullXtermRerenderGeneration);
        try
        {
            await SyncXtermFromVisibleLogAsync(isRestoreRender, reason, renderGeneration);
        }
        finally
        {
            var shouldScheduleAgain = false;
            lock (_fullXtermRerenderGate)
            {
                _fullXtermRerenderRunning = false;
                if (_fullXtermRerenderRequestedWhileRunning)
                {
                    _fullXtermRerenderRequestedWhileRunning = false;
                    _fullXtermRerenderQueued = true;
                    shouldScheduleAgain = true;
                }
            }

            if (shouldScheduleAgain)
            {
                ScheduleQueuedFullXtermRerender(debounce: true);
            }
            else
            {
                QueueXtermAppendRecoveryRetry();
            }
        }
    }

    private static string NormalizeFullXtermRerenderReason(string? reason)
    {
        return string.IsNullOrWhiteSpace(reason)
            ? "full re-render"
            : reason.Trim();
    }

    private static string MergeFullXtermRerenderReason(string existingReason, string nextReason)
    {
        var existing = NormalizeFullXtermRerenderReason(existingReason);
        var next = NormalizeFullXtermRerenderReason(nextReason);
        if (string.Equals(existing, next, StringComparison.Ordinal))
        {
            return existing;
        }

        if (string.Equals(existing, "full re-render", StringComparison.Ordinal) &&
            !string.Equals(next, "full re-render", StringComparison.Ordinal))
        {
            return next;
        }

        if (existing.Contains(next, StringComparison.Ordinal))
        {
            return existing;
        }

        var merged = $"{existing}; {next}";
        return merged.Length <= 160 ? merged : merged[^160..];
    }

    private static bool ShouldForceFullRerenderWhileMinimized(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        var normalized = reason.Trim();
        return normalized.Contains("RX view", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("direction prefix", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("timestamp", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("capacity", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("filter", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("profile", StringComparison.OrdinalIgnoreCase);
    }

    private void QueueRestoreRerenderRetry()
    {
        if (_restoreRerenderRetryCount >= 1 || IsClosingOrClosed)
        {
            return;
        }

        _restoreRerenderRetryCount++;
        DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(750);
            if (!IsClosingOrClosed &&
                !_fullXtermRerenderRunning &&
                !_fullXtermRerenderQueued &&
                !_isVisualAppendSuspendedForMinimize &&
                !_viewModel.IsLogRenderingPaused &&
                _xtermNeedsFullRerenderAfterRestore)
            {
                QueueXtermFullRerenderAfterRestore("restore retry");
            }
        });
    }

    private async Task InitializeXtermWebViewAsync()
    {
        try
        {
            var assetDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "xterm");
            var indexPath = Path.Combine(assetDirectory, "index.html");
            if (!File.Exists(indexPath))
            {
                _viewModel.RecordXtermAppendError($"xterm asset missing: {indexPath}");
                return;
            }

            var environment = await _host.WebEnvironment;
            if (IsClosingOrClosed) return;
            await XtermLogWebView.EnsureCoreWebView2Async(environment);
            if (IsClosingOrClosed) return;
            XtermLogWebView.CoreWebView2.WebMessageReceived += OnXtermWebMessageReceived;
            XtermLogWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "serialmonitor.local",
                assetDirectory,
                CoreWebView2HostResourceAccessKind.Allow);
            try
            {
                await _xtermBackground.InitializeAsync(XtermLogWebView.CoreWebView2, _viewModel.CurrentProfilePath,
                    Path.GetDirectoryName(BundledCuteBackgroundPath)!, _xtermSearchCancellation.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Background setup failure must not prevent the log view loading.
                ReportXtermLayoutError($"xterm background initialization failed: {ex.Message}");
            }
            if (IsClosingOrClosed) return;
            XtermLogWebView.NavigationCompleted += OnXtermNavigationCompleted;
            XtermLogWebView.Source = new Uri($"https://serialmonitor.local/index.html?colorScheme={XtermColorScheme}");
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermAppendError($"xterm WebView2 init failed: {ex.Message}");
        }
    }

    private async void OnLogRestoreProgressTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        => await UpdateLogRestoreProgressAsync();

    private async Task CloseXtermWebViewAsync()
    {
        try { await _xtermInitializationTask.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
        _isXtermReady = false;
        try
        {
            XtermLogWebView.NavigationCompleted -= OnXtermNavigationCompleted;
            if (XtermLogWebView.CoreWebView2 is { } core)
                core.WebMessageReceived -= OnXtermWebMessageReceived;
            _xtermBackground.Release();
            XtermLogWebView.Close();
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("MainWindow.CloseXtermWebViewAsync", ex); }
    }

    private async void OnXtermNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        FailPendingXtermAppendAcknowledgements();
        var wasReady = _isXtermReady;
        _isXtermReady = false;
        _scrollbackSetting.Reset();
        _fontSetting.Reset();
        if (!args.IsSuccess)
        {
            _viewModel.RecordXtermAppendError($"xterm navigation failed: {args.WebErrorStatus}");
            return;
        }

        try
        {
            if (!IsTerminalDocument(sender.CoreWebView2) ||
                TryParseScriptBoolean(await ExecuteXtermScriptAsync(
                    XtermScript.Start(Interlocked.Read(ref _nextXtermAppendRequestId)))) != true)
                throw new InvalidOperationException("Terminal message receiver is unavailable.");
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermAppendError(ex.Message);
            return;
        }
        if (IsClosingOrClosed) return;

        // Only the first, empty browser can consume startup deltas. Reloads,
        // pre-existing history and changed filters still need a fresh snapshot.
        var initialDelta = !wasReady && !_xtermNeedsFullRerenderAfterRestore &&
            (HasSuspendedXtermWork() || _viewModel.Log.CurrentVisibleLineCount == 0);
        _isXtermReady = true;
        if (initialDelta && !IsXtermVisualAppendSuspended())
            QueueXtermDeltaCatchUpAfterRestore("xterm ready");
        _xtermBackground.Reset();
        _viewModel.SetXtermReady(true);
        UpdateLogNavigationActivity();
        await SyncXtermColorSchemeAsync();
        await SyncXtermBackgroundAsync();
        await SyncXtermScrollbackSizeAsync();
        await SyncXtermFontAsync();
        await SyncXtermHexSelectionHintModeAsync();
        await SyncXtermAutoScrollContextMenuAsync();
        await SyncXtermCommandShortcutsAsync();
        await SyncXtermDirectInputAsync();
        if (IsClosingOrClosed) return;
        QueueXtermFit();
        if (initialDelta) return;
        if (_xtermNeedsFullRerenderAfterRestore)
        {
            QueueXtermFullRerenderAfterRestore("xterm ready");
        }
        else
        {
            QueueFullXtermRerender("xterm ready", debounce: false);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        if (args.PropertyName == nameof(MainViewModel.IsTerminalDirectInputEnabled))
        {
            UpdateTerminalDirectInputIcon();
            _ = SyncXtermDirectInputAsync();
        }
        if (args.PropertyName == nameof(MainViewModel.IsTerminalDirectInputLocked))
            _ = SyncXtermDirectInputLockAsync();
        if (args.PropertyName == nameof(MainViewModel.TerminalDirectInputLocalEcho))
            _ = SyncXtermDirectInputLocalEchoAsync();
        if (args.PropertyName is nameof(MainViewModel.TerminalEnter) or
            nameof(MainViewModel.TerminalBackspace) or nameof(MainViewModel.TerminalReceiveNewline))
            _ = SyncXtermConsoleSettingsAsync();
        if (args.PropertyName is nameof(MainViewModel.SelectedRxLineEnding) or
            nameof(MainViewModel.SelectedTimestampDisplayFormatOption) or
            nameof(MainViewModel.ShowTimestampInLogView) or nameof(MainViewModel.ShowRxTxDirectionPrefixInLogView))
            UpdateSequenceResultLogPresentation();
        if (args.PropertyName == nameof(MainViewModel.SavedCommandShortcuts))
        {
            _ = SyncXtermCommandShortcutsAsync();
        }
        if (args.PropertyName == nameof(MainViewModel.ConnectionStateText))
            UpdateConnectionStateColor();
        if (args.PropertyName is nameof(MainViewModel.ConnectionStateText) or nameof(MainViewModel.IsHexRxViewSelected)
            or nameof(MainViewModel.CanToggleConnection) or nameof(MainViewModel.CanEditConnectionSettings))
            ArrangeToolbar();
        if (args.PropertyName == nameof(MainViewModel.SelectedAppTheme))
        {
            ApplySelectedTheme();
        }
        if (args.PropertyName is nameof(MainViewModel.FileLoggingEnabled) or nameof(MainViewModel.LogFolderSummary))
        {
            UpdateFileLoggingActionColor();
        }
        if (args.PropertyName == nameof(MainViewModel.IsSequenceRunning))
        {
            UpdateSequenceStateVisuals();
        }

        if (args.PropertyName == nameof(MainViewModel.SelectedSearchResult) &&
            _viewModel.SelectedSearchResult is not null) QueueSearchResultScroll();

        if (args.PropertyName == nameof(MainViewModel.EffectiveXtermScrollbackSize))
        {
            _ = SyncXtermScrollbackSizeAsync();
        }

        if (args.PropertyName == nameof(MainViewModel.EffectiveXtermFontCssFamily) ||
            args.PropertyName == nameof(MainViewModel.XtermFontSize))
        {
            _ = SyncXtermFontAsync();
        }

        if (args.PropertyName == nameof(MainViewModel.SelectedRxDisplayMode))
        {
            _ = SyncXtermHexSelectionHintModeAsync();
        }

        if (args.PropertyName == nameof(MainViewModel.IsAutoScrollEnabled))
        {
            _ = SyncXtermAutoScrollContextMenuAsync();
            if (_viewModel.IsEffectiveXtermAutoScrollEnabled &&
                !_isVisualAppendSuspendedForMinimize)
            {
                _ = ScrollXtermToBottomAsync("Auto Scroll enabled");
            }
        }

        if (args.PropertyName == nameof(MainViewModel.IsXtermAppendBackpressureActive) &&
            !_viewModel.IsXtermAppendBackpressureActive)
        {
            var hadDeferredRerender = _xtermFullRerenderDeferredForBackpressure;
            QueueDeferredFullXtermRerenderAfterBackpressure();
            if (!hadDeferredRerender &&
                _viewModel.IsEffectiveXtermAutoScrollEnabled &&
                !_isVisualAppendSuspendedForMinimize)
            {
                _ = ScrollXtermToBottomAsync(
                    "Auto Scroll resumed after xterm backlog",
                    onlyIfFollowing: true);
            }
        }

        if (args.PropertyName == nameof(MainViewModel.IsLogRenderingPaused) &&
            !_viewModel.IsLogRenderingPaused &&
            !_isVisualAppendSuspendedForMinimize)
        {
            if (_xtermNeedsFullRerenderAfterRestore)
            {
                QueueXtermFullRerenderAfterRestore("rendering resumed");
            }
            else
            {
                QueueXtermDeltaCatchUpAfterRestore("rendering resumed");
            }
        }

        if (args.PropertyName == nameof(MainViewModel.CuteBackgroundImageRevision))
        {
            _cachedCuteBackgroundImage = null;
            _lastAppliedCuteBackgroundEnabled = null;
        }

        if (args.PropertyName == nameof(MainViewModel.CuteBackgroundImageRevision) ||
            args.PropertyName == nameof(MainViewModel.CuteBackgroundMode) ||
            args.PropertyName == nameof(MainViewModel.CuteBackgroundImagePath) ||
            args.PropertyName == nameof(MainViewModel.CuteBackgroundOpacity))
        {
            UpdateCuteBackgroundImage();
        }

        if (args.PropertyName == nameof(MainViewModel.XtermBackgroundOpacity))
        {
            _ = SyncXtermBackgroundAsync();
        }

        if (args.PropertyName == nameof(MainViewModel.BackgroundPosition))
            UpdateCuteBackgroundLayout();
    }

    private async Task SyncXtermBackgroundAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed || XtermLogWebView.CoreWebView2 is not { } webView) return;
        try
        {
            var imagePath = _viewModel.CuteBackgroundMode ? _lastAppliedCuteBackgroundPath ?? string.Empty : string.Empty;
            var layout = GetXtermBackgroundLayout();
            // Wait for native layout instead of briefly drawing a second,
            // independently fitted image during startup.
            if (!string.IsNullOrEmpty(imagePath) && layout is null) return;
            using var timeout = new CancellationTokenSource(XtermScriptExecutionTimeout);
            await _xtermBackground.ApplyAsync(webView, imagePath,
                _viewModel.XtermBackgroundOpacity, _viewModel.CuteBackgroundImageRevision, layout, timeout.Token);
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm background update failed: {ex.Message}");
        }
    }

    private XtermBackgroundLayout? GetXtermBackgroundLayout()
    {
        if (_lastAppliedBackgroundImageLayout is not { } layout ||
            !CuteBackgroundCanvas.IsLoaded || !XtermLogWebView.IsLoaded ||
            XtermLogWebView.ActualWidth <= 0 || XtermLogWebView.ActualHeight <= 0) return null;
        // The image's arranged offset can still belong to the previous source.
        // Map the same canvas rectangle that positions the native image.
        var bounds = CuteBackgroundCanvas.TransformToVisual(XtermLogWebView).TransformBounds(
            new Windows.Foundation.Rect(layout.Left, layout.Top, layout.Width, layout.Height));
        return new XtermBackgroundLayout(
            Math.Round(bounds.X / XtermLogWebView.ActualWidth, 6),
            Math.Round(bounds.Y / XtermLogWebView.ActualHeight, 6),
            Math.Round(bounds.Width / XtermLogWebView.ActualWidth, 6),
            Math.Round(bounds.Height / XtermLogWebView.ActualHeight, 6));
    }

    private void BackgroundLayout_Updated(object? sender, object args) => QueueXtermBackgroundLayoutSync();

    private void QueueXtermBackgroundLayoutSync()
    {
        if (!_isXtermReady || IsClosingOrClosed || !_viewModel.CuteBackgroundMode) return;
        try
        {
            var layout = GetXtermBackgroundLayout();
            if (layout is null || layout == _lastObservedBackgroundLayout) return;
            _lastObservedBackgroundLayout = layout;
            _backgroundLayoutSyncPending = true;
            if (_backgroundLayoutSyncQueued) return;
            _backgroundLayoutSyncQueued = DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    // One active update plus the latest layout, even if the
                    // browser is busy while the window is being resized.
                    while (_backgroundLayoutSyncPending && !IsClosingOrClosed)
                    {
                        _backgroundLayoutSyncPending = false;
                        await SyncXtermBackgroundAsync();
                    }
                }
                finally { _backgroundLayoutSyncQueued = false; }
            });
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm background layout failed: {ex.Message}");
        }
    }

    private void UpdateConnectionStateColor()
    {
        if (!_viewModel.IsSerialConnectionFaulted)
        {
            ConnectionStateTextBlock.ClearValue(TextBlock.ForegroundProperty);
            return;
        }

        var resources = Application.Current.Resources;
        var themeKey = _themeSettings.HighContrast ? "HighContrast" : Root.ActualTheme.ToString();
        if (resources.ThemeDictionaries.TryGetValue(themeKey, out var theme) && theme is ResourceDictionary themeResources)
        {
            resources = themeResources;
        }
        if (resources.TryGetValue("ErrorTextBrush", out var resource) && resource is Brush brush)
        {
            ConnectionStateTextBlock.Foreground = brush;
        }
    }

    private void UpdateSequenceStateVisuals()
    {
        if (IsClosingOrClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(UpdateSequenceStateVisuals);
            return;
        }

        var brushKey = _viewModel.IsSequenceRunning
            ? "FileLoggingEnabledTextBrush"
            : "FileLoggingDisabledTextBrush";
        if (Application.Current.Resources.TryGetValue(brushKey, out var resource) && resource is Brush brush)
        {
            SequenceStateText.Foreground = brush;
        }
    }

    private void UpdateFileLoggingActionColor()
    {
        if (IsClosingOrClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(UpdateFileLoggingActionColor);
            return;
        }

        // Color describes the button's action: start (accent), stop (red).
        FileLoggingIcon.Glyph = _viewModel.FileLoggingEnabled ? "\uE71A" : "\uE7C8";
        if (!_viewModel.FileLoggingEnabled && !_viewModel.CanStartFileLogging)
        {
            FileLoggingIcon.ClearValue(FontIcon.ForegroundProperty);
            FileLoggingSettingsToggleTextBlock.ClearValue(TextBlock.ForegroundProperty);
            return;
        }
        var brushKey = _viewModel.FileLoggingEnabled
            ? "ErrorTextBrush"
            : "LoggingStartActionBrush";
        var resources = Application.Current.Resources;
        var theme = _themeSettings.HighContrast ? "HighContrast" : Root.ActualTheme.ToString();
        if (resources.ThemeDictionaries.TryGetValue(theme, out var dictionary) && dictionary is ResourceDictionary themed)
            resources = themed;
        if (resources.TryGetValue(brushKey, out var resource) && resource is Brush brush)
        {
            FileLoggingIcon.Foreground = brush;
            FileLoggingSettingsToggleTextBlock.Foreground = brush;
        }
    }

    private void UpdateCuteBackgroundImage() => _ = ApplyBackgroundImageAsync();

    private async Task ApplyBackgroundImageAsync()
    {
        _backgroundCheck?.Cancel();
        if (IsClosingOrClosed) return;
        using var request = _backgroundCheck = new CancellationTokenSource();
        try
        {
            var enabled = _viewModel.CuteBackgroundMode;
            var customPath = _viewModel.CuteBackgroundImagePath?.Trim() ?? string.Empty;
            var opacity = _viewModel.CuteBackgroundOpacity;
            var bundledPath = BundledCuteBackgroundPath;
            var customExists = false;
            var bundledExists = false;
            string? error = null;

            if (enabled)
            {
                if (!string.IsNullOrWhiteSpace(customPath))
                {
                    try { customExists = await _backgroundChecks.RunAsync(() => File.Exists(customPath), request.Token); }
                    catch (TimeoutException ex) { error = ex.Message; }
                }
                if (!customExists)
                    bundledExists = await _backgroundChecks.RunAsync(() => File.Exists(bundledPath), request.Token);
                if (request.IsCancellationRequested || IsClosingOrClosed) return;
            }

            var resolvedPath = string.Empty;
            var source = "none";

            if (enabled)
            {
                if (customExists)
                {
                    resolvedPath = customPath;
                    source = "custom path";
                }
                else if (bundledExists)
                {
                    resolvedPath = bundledPath;
                    if (string.IsNullOrWhiteSpace(customPath))
                    {
                        source = "bundled default";
                    }
                    else
                    {
                        source = "fallback bundled default";
                        error ??= $"Custom background image not found; using bundled default: {customPath}";
                    }
                }
                else
                {
                    error ??= string.IsNullOrWhiteSpace(customPath)
                        ? "Bundled background image not found."
                        : "Custom and bundled background images were not found.";
                }
            }

            var stateUnchanged =
                _lastAppliedCuteBackgroundEnabled == enabled &&
                string.Equals(_lastAppliedCuteBackgroundPath, resolvedPath, StringComparison.Ordinal) &&
                string.Equals(_lastAppliedCuteBackgroundCustomPath, customPath, StringComparison.Ordinal) &&
                string.Equals(_lastAppliedCuteBackgroundSource, source, StringComparison.Ordinal) &&
                _lastAppliedCuteBackgroundOpacity.HasValue &&
                Math.Abs(_lastAppliedCuteBackgroundOpacity.Value - opacity) < 0.0001;

            if (stateUnchanged)
            {
                _viewModel.RecordCuteBackgroundApplySkipped();
                return;
            }

            var pathChanged = !string.Equals(_lastAppliedCuteBackgroundPath, resolvedPath, StringComparison.Ordinal);
            _lastAppliedCuteBackgroundEnabled = enabled;
            _lastAppliedCuteBackgroundPath = resolvedPath;
            _lastAppliedCuteBackgroundCustomPath = customPath;
            _lastAppliedCuteBackgroundSource = source;
            _lastAppliedCuteBackgroundOpacity = opacity;

            if (string.IsNullOrWhiteSpace(resolvedPath))
            {
                if (CuteBackgroundImage.Source is not null)
                {
                    CuteBackgroundImage.Source = null;
                    UpdateCuteBackgroundLayout();
                }

                _cachedCuteBackgroundPath = null;
                _cachedCuteBackgroundImage = null;
                _viewModel.RecordCuteBackgroundApplyResult(
                    fileExists: false,
                    loaded: false,
                    error: error,
                    source: source,
                    bundledPath: bundledPath);
                return;
            }

            if (pathChanged ||
                _cachedCuteBackgroundImage is null ||
                !string.Equals(_cachedCuteBackgroundPath, resolvedPath, StringComparison.Ordinal))
            {
                _cachedCuteBackgroundImage = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    DecodePixelWidth = 2560,
                    UriSource = new Uri(resolvedPath, UriKind.Absolute)
                };
                _cachedCuteBackgroundPath = resolvedPath;
                _viewModel.RecordCuteBackgroundImageReloaded();
            }

            if (!ReferenceEquals(CuteBackgroundImage.Source, _cachedCuteBackgroundImage))
            {
                CuteBackgroundImage.Source = _cachedCuteBackgroundImage;
                UpdateCuteBackgroundLayout();
            }

            _viewModel.RecordCuteBackgroundApplyResult(
                fileExists: true,
                loaded: true,
                error: error,
                source: source,
                bundledPath: bundledPath);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested || IsClosingOrClosed) return;
            if (CuteBackgroundImage.Source is not null)
            {
                CuteBackgroundImage.Source = null;
            }

            _cachedCuteBackgroundPath = null;
            _cachedCuteBackgroundImage = null;
            _viewModel.RecordCuteBackgroundApplyResult(
                fileExists: false,
                loaded: false,
                error: $"Background image failed to load: {ex.Message}",
                source: "none",
                bundledPath: BundledCuteBackgroundPath);
        }
        finally
        {
            if (ReferenceEquals(_backgroundCheck, request))
            {
                _backgroundCheck = null;
                // Only publish the path resolved for the current preset.
                await SyncXtermBackgroundAsync();
            }
        }
    }

    private void OnXtermWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        using var work = UiWorkScope.Start();
        if (IsClosingOrClosed)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var typeElement))
            {
                return;
            }

            var messageType = typeElement.GetString();
            if (messageType == "inspectHexSelection")
            {
                if (args.Source.StartsWith(XtermDocumentPrefix, StringComparison.OrdinalIgnoreCase))
                    HandleHexSelectionRequest(sender, root);
                return;
            }
            if (_backgroundTab && messageType is "terminalInput" or "shortcut" or "markerShortcut" or
                "serialTab" or "openLogNavigation" or "copySelection" or "contextMenuRequested" or "contextMenuAction") return;

            if (string.Equals(messageType, "xtermBackgroundError", StringComparison.Ordinal))
            {
                if (args.Source.StartsWith("https://serialmonitor.local/", StringComparison.OrdinalIgnoreCase))
                    _viewModel.RecordXtermLayoutError("xterm background image could not be loaded; using the plain background.");
                return;
            }
            if (string.Equals(messageType, "terminalSearchChanged", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("sessionId", out var session) && session.TryGetInt64(out var sessionId) &&
                    root.TryGetProperty("revision", out var revision) && revision.TryGetInt64(out var value))
                    _viewModel.TerminalScreenSearchChanged(sessionId, value);
                return;
            }
            if (string.Equals(messageType, "terminalInputEchoError", StringComparison.Ordinal))
            {
                HandleXtermDirectEchoError(root);
                return;
            }
            if (string.Equals(messageType, "terminalInput", StringComparison.Ordinal))
            {
                if (args.Source.StartsWith("https://serialmonitor.local/", StringComparison.OrdinalIgnoreCase))
                    HandleXtermDirectInput(root);
                return;
            }
            if (string.Equals(messageType, "openLogNavigation", StringComparison.Ordinal))
            {
                _ = OpenLogNavigationAsync();
                return;
            }
            if (string.Equals(messageType, "navigationJump", StringComparison.Ordinal))
            {
                _viewModel.IsAutoScrollEnabled = false;
                return;
            }

            if (string.Equals(messageType, "navigationError", StringComparison.Ordinal))
            {
                var error = root.TryGetProperty("error", out var navigationError) ? navigationError.GetString() : "unknown error";
                _viewModel.RecordXtermLayoutError($"Log navigation failed: {error}");
                return;
            }
            if (string.Equals(messageType, "xtermAppendCompleted", StringComparison.Ordinal))
            {
                if (!args.Source.StartsWith(XtermDocumentPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !root.TryGetProperty("requestId", out var requestIdElement) ||
                    !requestIdElement.TryGetInt64(out var requestId))
                {
                    return;
                }

                var success = !root.TryGetProperty("success", out var successElement) ||
                    successElement.ValueKind == JsonValueKind.True;
                if (CompleteXtermAppendAcknowledgement(requestId, success) && success &&
                    !_isVisualAppendSuspendedForMinimize && requestId > _lastHiddenXtermRequestId &&
                    root.TryGetProperty("frameWaitMs", out var frame) && frame.ValueKind == JsonValueKind.Number &&
                    frame.TryGetInt32(out var delay) && delay >= 50)
                    _viewModel.RecordLateXtermFrame(delay);
                return;
            }

            if (string.Equals(messageType, "xtermHistoryError", StringComparison.Ordinal))
            {
                var error = root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : "unknown error";
                _viewModel.RecordXtermLayoutError($"xterm history compression failed: {error}");
                return;
            }

            if (string.Equals(messageType, "xtermFontLoadFailed", StringComparison.Ordinal))
            {
                var error = root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : "unknown error";
                _viewModel.RecordXtermFontLoadWarning($"xterm bundled font load failed; using fallback: {error}");
                return;
            }

            if (string.Equals(messageType, "shortcut", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("shortcut", out var shortcutElement))
                {
                    _ = ExecuteSavedCommandShortcutAsync(shortcutElement.GetString());
                }

                return;
            }

            if (string.Equals(messageType, "markerShortcut", StringComparison.Ordinal))
            {
                _ = _viewModel.AddDefaultMarkerAsync();
                return;
            }

            if (string.Equals(messageType, "serialTab", StringComparison.Ordinal))
            {
                if (root.TryGetProperty("action", out var tabAction))
                    _host.TerminalTabCommand(this, tabAction.GetString());
                else if (root.TryGetProperty("previous", out var previous) &&
                    previous.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    MoveSerialTab(previous.GetBoolean());
                return;
            }

            if (string.Equals(messageType, "searchShortcut", StringComparison.Ordinal))
            {
                var action = root.TryGetProperty("action", out var actionElement)
                    ? actionElement.GetString()
                    : string.Empty;
                var source = root.TryGetProperty("source", out var sourceElement)
                    ? sourceElement.GetString()
                    : "xterm";
                HandleSearchShortcut(action, source ?? "xterm");
                return;
            }

            if (string.Equals(messageType, "toggleAutoScroll", StringComparison.Ordinal))
            {
                _viewModel.IsAutoScrollEnabled = !_viewModel.IsAutoScrollEnabled;
                return;
            }

            if (string.Equals(messageType, "copySelection", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("text", out var textElement))
                {
                    return;
                }

                var selectedText = textElement.GetString();
                if (string.IsNullOrEmpty(selectedText))
                {
                    return;
                }

                _ = CopyLogSelectionAsync(selectedText, fromMenu: false);
                return;
            }

            if (messageType == "contextMenuRequested" && args.Source.StartsWith("https://serialmonitor.local/", StringComparison.Ordinal))
            {
                ShowLogMenu(root);
                return;
            }
            if (string.Equals(messageType, "contextMenuAction", StringComparison.Ordinal))
            {
                var action = root.TryGetProperty("action", out var actionElement)
                    ? actionElement.GetString()
                    : string.Empty;
                var selectedText = root.TryGetProperty("selectedText", out var selectedTextElement)
                    ? selectedTextElement.GetString()
                    : string.Empty;
                _ = HandleXtermContextMenuActionAsync(action, selectedText);
            }
        }
        catch (Exception ex)
        {
            _viewModel.RecordXtermCopyError($"xterm message failed: {ex.Message}");
        }
    }

    private async Task HandleXtermContextMenuActionAsync(string? action, string? selectedText)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        try
        {
            switch (action)
            {
                case "copy":
                    await CopyLogSelectionAsync(selectedText, fromMenu: true);
                    break;

                case "copyAllVisible":
                    await CopyLogRangeAsync(null);
                    break;

                case "copySinceLastTx":
                    await CopyLogRangeAsync(LogDirection.Tx);
                    break;

                case "copySinceLastMark":
                    await CopyLogRangeAsync(LogDirection.Mark);
                    break;

                case "toggleAutoScroll":
                    _viewModel.IsAutoScrollEnabled = !_viewModel.IsAutoScrollEnabled;
                    break;

                case "clear":
                    await _viewModel.ClearScreenFromXtermContextMenuAsync();
                    break;

                case "quickMarker":
                    await _viewModel.AddDefaultMarkerAsync();
                    _viewModel.RecordXtermContextMenuAction("Quick marker");
                    break;

                case "searchSelected":
                    await _viewModel.SearchSelectedTextFromXtermAsync(selectedText);
                    break;

                default:
                    _viewModel.RecordXtermContextMenuError($"Unknown xterm context menu action: {action ?? "(null)"}");
                    break;
            }
        }
        catch (Exception ex)
        {
            if (string.Equals(action, "copySinceLastTx", StringComparison.Ordinal))
            {
                _viewModel.RecordCopySinceLastTxError($"Copy since last TX failed: {ex.Message}");
                return;
            }

            if (string.Equals(action, "copySinceLastMark", StringComparison.Ordinal))
            {
                _viewModel.RecordCopySinceLastMarkError($"Copy since last MARK failed: {ex.Message}");
                return;
            }

            _viewModel.RecordXtermContextMenuError($"xterm context menu action failed: {ex.Message}");
        }
    }

    private async Task CopyLogSelectionAsync(string? text, bool fromMenu)
    {
        try
        {
            if (!await CopyTextToClipboardAsync(text, "Copy")) return;
            _viewModel.RecordXtermCopySuccess(text!.Length);
            if (fromMenu) _viewModel.RecordXtermContextMenuAction("Copy xterm selection");
        }
        catch (Exception ex)
        {
            if (fromMenu) _viewModel.RecordXtermContextMenuError($"Copy failed: {ex.Message}");
            else _viewModel.RecordXtermCopyError($"Copy failed: {ex.Message}");
        }
    }

    private async Task<bool> CopyTextToClipboardAsync(string? text, string label)
    {
        if (string.IsNullOrEmpty(text))
        {
            _viewModel.RecordXtermContextMenuError($"{label} failed: no text available.");
            return false;
        }

        using var request = _logCopy.TryBegin(text);
        if (request is null) return false;
        try
        {
            await ClipboardTextCopy.CopyAsync(text, request.Token);
            return _logCopy.IsCurrent(request);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _logCopy.Complete(request);
        }
    }

    private async Task SyncXtermFromVisibleLogAsync(
        bool isRestoreRender = false,
        string reason = "full re-render",
        long renderGeneration = 0)
    {
        if (!_isXtermReady || IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0)
        {
            return;
        }

        if (IsXtermVisualAppendSuspended())
        {
            MarkXtermFullRerenderNeeded(reason);
            _viewModel.RecordFullXtermRerenderCanceled(
                reason,
                "xterm visual append is suspended");
            return;
        }

        if (_viewModel.IsLogRenderingPaused)
        {
            MarkXtermFullRerenderNeeded(reason);
            _viewModel.RecordFullXtermRerenderCanceled(
                reason,
                "rendering is paused");
            return;
        }

        var restoreStartedAt = DateTimeOffset.Now;
        var renderStartedAt = restoreStartedAt;
        var renderEntryXtermGeneration = Interlocked.Read(ref _xtermRenderGeneration);
        XtermScrollState? previousScrollState = null;
        var finalScrollAction = "unchanged";
        var scrollRestoreAttempted = false;
        var suppressedIntermediateAutoScrollCount = 0;
        var clearCount = 0;
        var visibilityToggleCount = 0;
        var overlayLineCount = _viewModel.Log.CurrentVisibleLineCount;
        var showRestoreOverlay = false;

        if (renderGeneration <= 0)
        {
            renderGeneration = Interlocked.Increment(ref _fullXtermRerenderGeneration);
        }

        if (isRestoreRender)
        {
            _viewModel.RecordRestoreRenderStarted();
        }

        _viewModel.RecordFullXtermRerenderStarted(reason, renderGeneration);

        await _xtermAppendGate.WaitAsync();
        try
        {
            // Delta restores share this overlay. Keep show and hide inside the same gate,
            // and recheck the display state after the WebView2 call.
            showRestoreOverlay = !IsClosingOrClosed && _isXtermReady &&
                ShouldShowLogRestoreOverlay(isRestoreRender, overlayLineCount);
            if (showRestoreOverlay)
            {
                await ShowLogRestoreOverlayAsync(
                    isRestoreRender
                        ? UiText.Get("LogRestoreTitle", "Restoring log view")
                        : UiText.Get("LogRedrawTitle", "Redrawing log view"));
            }

            if (IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0) return;
            if (renderEntryXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration))
            {
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "superseded",
                    "xterm full re-render superseded before it started",
                    renderGeneration,
                    canceled: true);
                return;
            }

            if (IsXtermVisualAppendSuspended() ||
                _viewModel.IsLogRenderingPaused)
            {
                MarkXtermFullRerenderNeeded("xterm sync suspended");
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "suspended",
                    "xterm sync suspended",
                    renderGeneration,
                    canceled: true);
                return;
            }

            var idle = await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(5));
            if (IsClosingOrClosed) return;
            if (!idle)
            {
                if (renderEntryXtermGeneration == Interlocked.Read(ref _xtermRenderGeneration))
                {
                    MarkXtermFullRerenderNeeded("xterm queue busy before redraw");
                    QueueRestoreRerenderRetry();
                }
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "busy",
                    "xterm append queue did not become idle before full re-render",
                    renderGeneration,
                    canceled: true);
                return;
            }
            await SyncXtermScrollbackSizeAsync();
            if (IsClosingOrClosed) return;
            previousScrollState = await GetXtermScrollStateAsync();
            if (IsClosingOrClosed) return;
            var shouldScrollToBottomAfterRender =
                !_viewModel.IsXtermAppendBackpressureActive &&
                previousScrollState?.AtBottom == true;

            if (renderEntryXtermGeneration != Interlocked.Read(ref _xtermRenderGeneration))
            {
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "superseded",
                    "xterm full re-render superseded before snapshot",
                    renderGeneration,
                    canceled: true);
                return;
            }

            var xtermRenderGeneration = Interlocked.Increment(ref _xtermRenderGeneration);
            var snapshot = _viewModel.Log.CaptureXtermSnapshot();
            var currentVisibleLineCount = _viewModel.Log.CurrentVisibleLineCount;
            var displayedLineCount = _viewModel.Log.DisplayedLineCount;
            // Only discard work covered by this snapshot. The tab can be hidden
            // again while WebView2 parses it, queuing newer deltas or a rebuild.
            ClearSuspendedXtermBatches();
            _xtermNeedsFullRerenderAfterRestore = false;
            _pendingXtermFullRerenderReason = "full re-render";
            _viewModel.SetXtermNeedsFullRerenderAfterRestore(false);
            // The bulk-replace bridge does not scroll between transport chunks.
            suppressedIntermediateAutoScrollCount = 0;

            var lifetime = _xtermSearchCancellation.Token;
            var totalChars = snapshot.Measure(lifetime);
            if (IsClosingOrClosed) return;
            _viewModel.RecordXtermAppendQueued(totalChars);
            var appendCompleted = false;
            try
            {
                appendCompleted = await ReplaceXtermLogAsync(
                    snapshot, totalChars,
                    autoScroll: false,
                    expectedGeneration: xtermRenderGeneration);
                clearCount = 1;
            }
            finally
            {
                if (!IsClosingOrClosed) _viewModel.RecordXtermAppendDequeued(totalChars);
            }

            if (IsClosingOrClosed) return;
            if (!appendCompleted)
            {
                if (xtermRenderGeneration != Interlocked.Read(ref _xtermRenderGeneration))
                {
                    _viewModel.RecordFullXtermRerenderEndedAfterError(
                        "superseded",
                        "xterm full re-render superseded by clear or a newer render",
                        renderGeneration,
                        canceled: true);
                    return;
                }

                MarkXtermFullRerenderNeeded("xterm sync append interrupted");
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "interrupted",
                    "xterm sync append interrupted",
                    renderGeneration,
                    canceled: true);
                QueueRestoreRerenderRetry();
                return;
            }

            idle = await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(30));
            if (IsClosingOrClosed) return;
            if (!idle)
            {
                if (xtermRenderGeneration == Interlocked.Read(ref _xtermRenderGeneration))
                {
                    MarkXtermFullRerenderNeeded("xterm full re-render completion interrupted");
                    QueueRestoreRerenderRetry();
                }
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "timeout",
                    "xterm full re-render completion timed out",
                    renderGeneration,
                    canceled: true);
                return;
            }

            if (xtermRenderGeneration != Interlocked.Read(ref _xtermRenderGeneration))
            {
                _viewModel.RecordFullXtermRerenderEndedAfterError(
                    "superseded",
                    "xterm full re-render superseded by clear or a newer render",
                    renderGeneration,
                    canceled: true);
                return;
            }

            _xtermSyncedThroughDisplayedLineCount = displayedLineCount;
            CompleteLiveXtermBatchesCoveredBySnapshot(displayedLineCount);
            _viewModel.RecordRenderedSequenceState(displayedLineCount,
                Math.Max(0, _viewModel.Log.DisplayedLineCount - displayedLineCount));

            if (shouldScrollToBottomAfterRender)
            {
                await ScrollXtermToBottomAsync("Full re-render final scroll");
                finalScrollAction = "bottom";
            }
            else if (previousScrollState?.Ok == true)
            {
                scrollRestoreAttempted = true;
                finalScrollAction = await RestoreXtermScrollStateAsync(previousScrollState)
                    ? "restored"
                    : "unchanged";
            }

            if (IsClosingOrClosed) return;
            _viewModel.RecordFullXtermRerenderCompleted(
                _viewModel.Log.CurrentVisibleLineCount,
                DateTimeOffset.Now - renderStartedAt,
                scrollRestoreAttempted,
                finalScrollAction,
                suppressedIntermediateAutoScrollCount,
                renderGeneration,
                clearCount,
                visibilityToggleCount);

            _restoreRerenderRetryCount = 0;
            if (isRestoreRender)
            {
                _viewModel.RecordRestoreRenderCompleted(
                    _viewModel.Log.CurrentVisibleLineCount,
                    DateTimeOffset.Now - restoreStartedAt);
            }
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordXtermAppendError($"xterm sync failed: {ex.Message}");
            _viewModel.RecordFullXtermRerenderEndedAfterError(
                "error",
                ex.Message,
                renderGeneration);
            MarkXtermFullRerenderNeeded("xterm sync failed");
            QueueRestoreRerenderRetry();
        }
        finally
        {
            if (showRestoreOverlay)
            {
                await HideLogRestoreOverlayAsync();
            }

            _xtermAppendGate.Release();
            QueueXtermAppendRecoveryRetry();
        }
    }

    private async Task<bool> AppendLogBatchToXtermAsync(LogTextBatch batch, long generation)
    {
        if (IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0) return true;
        var hasContent = !string.IsNullOrEmpty(batch.AppendedText) || batch.FirstRetainedLineId.HasValue;
        if (!_isXtermReady || !hasContent)
        {
            return !hasContent || IsClosingOrClosed;
        }

        var route = XtermAppendRoutingPolicy.GetRoute(
            batch.EndDisplayedLineCount,
            Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount),
            IsXtermVisualAppendSuspended(), isPrefixTrimOnly: batch.IsPrefixTrimOnly);
        if (route == XtermAppendRoute.AlreadyCovered)
        {
            return true;
        }

        if (route == XtermAppendRoute.Suspend)
        {
            EnqueueSuspendedXtermBatch(batch);
            return true;
        }

        await _xtermAppendGate.WaitAsync();
        try
        {
            if (IsClosingOrClosed || _viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0) return true;
            route = XtermAppendRoutingPolicy.GetRoute(
                batch.EndDisplayedLineCount,
                Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount),
                IsXtermVisualAppendSuspended(), isPrefixTrimOnly: batch.IsPrefixTrimOnly);
            if (route == XtermAppendRoute.AlreadyCovered)
            {
                return true;
            }

            if (route == XtermAppendRoute.Suspend)
            {
                EnqueueSuspendedXtermBatch(batch);
                return true;
            }

            if (generation != Interlocked.Read(ref _xtermRenderGeneration))
            {
                return batch.EndDisplayedLineCount <=
                    Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount);
            }

            var autoScroll = _viewModel.IsEffectiveXtermAutoScrollEnabled;
            if (!autoScroll && _viewModel.IsXtermAppendBackpressureActive && _viewModel.IsAutoScrollEnabled)
            {
                _viewModel.RecordXtermBackpressureAutoScrollSuppressed();
            }

            var appendCompleted = await ExecuteXtermAppendScriptAsync(batch.AppendedText, autoScroll,
                firstRetainedLineId: batch.FirstRetainedLineId);
            if (IsClosingOrClosed) return true;
            if (!appendCompleted)
            {
                return generation != Interlocked.Read(ref _xtermRenderGeneration) &&
                    batch.EndDisplayedLineCount <= Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount);
            }

            if (generation != Interlocked.Read(ref _xtermRenderGeneration))
            {
                return batch.EndDisplayedLineCount <= Interlocked.Read(ref _xtermSyncedThroughDisplayedLineCount);
            }

            _xtermSyncedThroughDisplayedLineCount = XtermAppendRoutingPolicy.AdvanceSyncedThrough(
                _xtermSyncedThroughDisplayedLineCount, batch.EndDisplayedLineCount);
            _viewModel.RecordRenderedSequenceState(
                _xtermSyncedThroughDisplayedLineCount,
                Math.Max(0, _viewModel.Log.DisplayedLineCount - _xtermSyncedThroughDisplayedLineCount));
            return true;
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermAppendError($"xterm append failed: {ex.Message}");
            return false;
        }
        finally
        {
            _xtermAppendGate.Release();
        }
    }

    private void CompleteLiveXtermBatch(LogTextBatch batch)
    {
        _viewModel.RecordXtermAppendDequeued(batch.AppendedText.Length);
        if (Interlocked.Add(ref _pendingLiveXtermCharacters, -batch.AppendedText.Length) < 0)
        {
            Interlocked.Exchange(ref _pendingLiveXtermCharacters, 0);
        }
        var pendingLines = Interlocked.Add(ref _pendingLiveXtermLines, -batch.LineCount);
        if (pendingLines < 0)
        {
            Interlocked.Exchange(ref _pendingLiveXtermLines, 0);
        }

        UpdateXtermAppendBackpressure();
    }

    private void UpdateXtermAppendBackpressure()
    {
        if (IsClosingOrClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(UpdateXtermAppendBackpressure);
            return;
        }

        var pendingLines = Math.Max(0, Volatile.Read(ref _pendingLiveXtermLines));
        var pendingCharacters = Math.Max(0, Interlocked.Read(ref _pendingLiveXtermCharacters));
        var highLineWatermark = Math.Min(
            XtermBackpressureHighLines,
            Math.Max(100, _viewModel.MaxVisibleLogLines / 2));
        var lowLineWatermark = Math.Min(
            XtermBackpressureLowLines,
            Math.Max(25, highLineWatermark / 4));
        if (!_viewModel.IsXtermAppendBackpressureActive)
        {
            if (pendingLines >= highLineWatermark ||
                pendingCharacters >= XtermBackpressureHighChars)
            {
                _viewModel.SetXtermAppendBackpressure(true);
            }

            return;
        }

        if (pendingLines <= lowLineWatermark &&
            pendingCharacters <= XtermBackpressureLowChars)
        {
            _viewModel.SetXtermAppendBackpressure(false);
        }
    }

    private static IEnumerable<XtermAppendChunk> SplitXtermBatch(string text, long? firstRetainedLineId) =>
        XtermAppendChunk.Split(text, firstRetainedLineId, XtermLiveAppendMaxLines, XtermLiveAppendMaxChars);

    private Task<bool> ExecuteXtermAppendScriptAsync(
        string text,
        bool autoScroll,
        long? expectedGeneration = null,
        long? firstRetainedLineId = null)
    {
        return ExecuteXtermAppendChunksAsync(
            SplitXtermBatch(text, firstRetainedLineId),
            autoScroll,
            expectedGeneration);
    }

    private const string XtermDocumentPrefix = "https://serialmonitor.local/index.html?";

    private static bool IsTerminalDocument(CoreWebView2? core) =>
        core?.Source?.StartsWith(XtermDocumentPrefix, StringComparison.OrdinalIgnoreCase) == true;

    private async Task<bool> PostXtermWriteAsync(string message, Task<bool> parsed, TimeSpan? timeout = null)
    {
        var core = XtermLogWebView.CoreWebView2;
        if (!_isXtermReady || IsClosingOrClosed || !IsTerminalDocument(core)) return false;
        core.PostWebMessageAsJson(message);
        // Only the exact request's parser acknowledgement means success.
        return await parsed.WaitAsync(timeout ?? XtermLiveAppendAckTimeout, _xtermSearchCancellation.Token);
    }

    private async Task<bool> PostRestoreBufferAsync(XtermRestoreBuffer buffer, long generation, bool replace, int lines,
        Action? bufferCopied = null)
    {
        var core = XtermLogWebView.CoreWebView2;
        bool Current() => !IsClosingOrClosed && _isXtermReady && !IsXtermVisualAppendSuspended() &&
            !_viewModel.IsTerminalDirectInputEnabled && _displayedDirectInputSessionId == 0 &&
            generation == Interlocked.Read(ref _xtermRenderGeneration) && IsTerminalDocument(core);
        if (!Current()) return false;

        var requestId = Interlocked.Increment(ref _nextXtermAppendRequestId);
        var acknowledgement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_xtermAppendAckGate) _xtermAppendAcknowledgements[requestId] = acknowledgement;
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var mapping = WebViewTextBuffer.TryCreate(core, buffer.ByteCount);
            var parsed = acknowledgement.Task;
            bool completed;
            if (mapping is not null)
            {
                await WebViewTextBuffer.WriteAsync(mapping, buffer.Bytes, buffer.ByteCount, _xtermSearchCancellation.Token);
                if (parsed.IsCompleted || !Current()) return false;
                var header = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"type\":\"terminalRestore\",\"requestId\":{requestId},\"replace\":{(replace ? "true" : "false")}}}");
                core.PostSharedBufferToScript(mapping, CoreWebView2SharedBufferAccess.ReadOnly, header);
                // Only the read-only mapping remains in flight. The formatter
                // can reuse its own scratch space while the parser runs.
                bufferCopied?.Invoke();
                completed = await parsed.WaitAsync(XtermLiveAppendAckTimeout, _xtermSearchCancellation.Token);
            }
            else
            {
                // Small commit or an older runtime. Never retry a posted write.
                var message = await Task.Run(() => replace
                    ? XtermScript.ReplaceMessage(buffer.ToString(), requestId)
                    : XtermScript.AppendMessage(buffer.ToString(), false, requestId, null, catchUp: true));
                if (parsed.IsCompleted || !Current()) return false;
                var posted = PostXtermWriteAsync(message, parsed);
                bufferCopied?.Invoke();
                completed = await posted;
            }
            if (!completed || IsClosingOrClosed || generation != Interlocked.Read(ref _xtermRenderGeneration))
                return false;
            if (!replace)
            {
                _viewModel.RecordXtermAppendDuration(Stopwatch.GetElapsedTime(started));
                _viewModel.RecordXtermAppendSuccess(lines, buffer.Length);
            }
            return true;
        }
        finally
        {
            lock (_xtermAppendAckGate) _xtermAppendAcknowledgements.Remove(requestId);
        }
    }

    // Large live writes share UTF-16 transport with restores, but retain frame
    // pacing and the caller's scroll policy. Fall back only before posting.
    private async Task<bool> PostAppendChunkAsync(string text, bool autoScroll, long requestId,
        long? sessionId, bool catchUp, long? generation, Task<bool> parsed)
    {
        bool Canceled() => parsed.IsCompleted || IsClosingOrClosed ||
            (generation.HasValue && generation != Interlocked.Read(ref _xtermRenderGeneration));
        if (text.Length >= XtermLiveSharedBufferMinChars && !sessionId.HasValue && !catchUp)
        {
            var core = XtermLogWebView.CoreWebView2;
            if (!_isXtermReady || !IsTerminalDocument(core) || Canceled()) return false;
            using var mapping = WebViewTextBuffer.TryCreate(core, checked(text.Length * sizeof(char)));
            if (mapping is not null)
            {
                using (var buffer = new XtermRestoreBuffer(text.Length))
                {
                    text.AsSpan().CopyTo(buffer.Characters);
                    buffer.Commit(text.Length);
                    await WebViewTextBuffer.WriteAsync(mapping, buffer.Bytes, buffer.ByteCount, _xtermSearchCancellation.Token);
                }
                if (Canceled() || !_isXtermReady || !IsTerminalDocument(core)) return false;
                var header = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"type\":\"terminalLive\",\"requestId\":{requestId},\"autoScroll\":{(autoScroll ? "true" : "false")}}}");
                core.PostSharedBufferToScript(mapping, CoreWebView2SharedBufferAccess.ReadOnly, header);
                return await parsed.WaitAsync(XtermLiveAppendAckTimeout, _xtermSearchCancellation.Token);
            }
        }

        var message = text.Length <= 32 * 1024
            ? XtermScript.AppendMessage(text, autoScroll, requestId, sessionId, catchUp)
            : await Task.Run(() => XtermScript.AppendMessage(text, autoScroll, requestId, sessionId, catchUp));
        return !Canceled() && await PostXtermWriteAsync(message, parsed,
            sessionId.HasValue ? ConsoleWriteTimeout : XtermLiveAppendAckTimeout);
    }

    private async Task<string> ExecuteXtermScriptAsync(string script, CancellationToken deadline = default)
    {
        var lifetime = _xtermSearchCancellation.Token;
        lifetime.ThrowIfCancellationRequested();
        if (deadline.CanBeCanceled)
        {
            // The caller linked this deadline to the WebView lifetime. An
            // unresponsive renderer may never complete the WinRT operation.
            deadline.ThrowIfCancellationRequested();
            return await XtermLogWebView.ExecuteScriptAsync(script).AsTask(deadline).WaitAsync(deadline);
        }
        using var timeout = new CancellationTokenSource(XtermScriptExecutionTimeout);
        return await XtermLogWebView.ExecuteScriptAsync(script).AsTask(timeout.Token).WaitAsync(lifetime);
    }

    private async Task<bool> ReplaceXtermLogAsync(LogViewModel.XtermSnapshot snapshot, int totalChars,
        bool autoScroll, long expectedGeneration)
    {
        _logRestoreProgress?.SetTotal(totalChars);
        if (IsClosingOrClosed || IsXtermVisualAppendSuspended() ||
            expectedGeneration != Interlocked.Read(ref _xtermRenderGeneration))
        {
            return false;
        }

        var completed = false;
        try
        {
            var token = _xtermSearchCancellation.Token;
            using var buffer = new XtermRestoreBuffer(Math.Clamp(totalChars + 64, 4096, XtermFullRenderTransportMaxChars));
            await using var reader = new XtermRestoreReader(snapshot.WriteChunks(buffer, token), token);
            reader.Prepare();
            var beginResult = await ExecuteXtermScriptAsync(
                XtermScript.BeginReplace(Interlocked.Read(ref _nextXtermAppendRequestId)));
            if (TryParseScriptBoolean(beginResult) != true) return false;

            // Stream a bounded chunk, wait until it is parsed, then release it.
            // Never queue a second full copy of the million-line snapshot in JS.
            // The 30-second deadline applies to each chunk's progress, not to
            // the total restore. Normal live appends remain behind _xtermAppendGate.
            var remaining = totalChars;
            Action prepare = reader.Prepare;
            while (await reader.ReadAsync() is int count)
            {
                remaining -= count;
                // Never post a second request before its predecessor is parsed.
                // Avoid speculative CPU work while the UI is under pressure.
                var next = remaining > 0 && !_host.Responsiveness.UnderPressure ? prepare : null;
                if (!await PostRestoreBufferAsync(buffer, expectedGeneration, replace: true, lines: 0, bufferCopied: next))
                    return false;
                _logRestoreProgress?.Advance(count);
            }

            completed = !IsClosingOrClosed &&
                expectedGeneration == Interlocked.Read(ref _xtermRenderGeneration);
            if (completed && autoScroll) await ScrollXtermToBottomAsync("Full re-render final chunk");
            return completed;
        }
        finally
        {
            if (!completed) await CancelPendingXtermWritesAsync();
        }
    }

    private async Task<bool> ExecuteXtermAppendChunksAsync(
        IEnumerable<XtermAppendChunk> chunks,
        bool autoScroll,
        long? expectedGeneration = null,
        long? directInputSessionId = null,
        bool catchUp = false)
    {
        foreach (var chunk in chunks)
        {
            if (!directInputSessionId.HasValue &&
                (_viewModel.IsTerminalDirectInputEnabled || _displayedDirectInputSessionId != 0)) return true;
            // A normal live batch is already bounded. Let an in-flight batch finish
            // during minimize so restore can resume from its sequence boundary.
            if (IsXtermVisualAppendSuspended() && expectedGeneration.HasValue)
            {
                MarkXtermFullRerenderNeeded("xterm append chunk suspended", chunk.LineCount, chunk.Text.Length);
                return false;
            }

            if (expectedGeneration.HasValue &&
                expectedGeneration.Value != Interlocked.Read(ref _xtermRenderGeneration))
            {
                return false;
            }

            var requestId = Interlocked.Increment(ref _nextXtermAppendRequestId);
            var acknowledgement = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_xtermAppendAckGate)
            {
                _xtermAppendAcknowledgements[requestId] = acknowledgement;
                if (directInputSessionId is long session) _pendingConsoleWrite = (session, acknowledgement);
            }

            var appendStartedAt = Stopwatch.GetTimestamp();
            try
            {
                var appendCompleted = await PostAppendChunkAsync(chunk.Text, autoScroll, requestId,
                    directInputSessionId, catchUp, expectedGeneration, acknowledgement.Task);
                if (IsClosingOrClosed) return false;
                _viewModel.RecordXtermAppendDuration(Stopwatch.GetElapsedTime(appendStartedAt));
                if (!appendCompleted)
                {
                    return false;
                }

                _viewModel.RecordXtermAppendSuccess(chunk.LineCount, chunk.Text.Length);

                if (expectedGeneration.HasValue &&
                    expectedGeneration.Value != Interlocked.Read(ref _xtermRenderGeneration))
                {
                    return false;
                }
            }
            finally
            {
                lock (_xtermAppendAckGate)
                {
                    _xtermAppendAcknowledgements.Remove(requestId);
                    if (ReferenceEquals(_pendingConsoleWrite?.Reply, acknowledgement)) _pendingConsoleWrite = null;
                }
            }

            if (IsClosingOrClosed)
            {
                return false;
            }

            await Task.Yield();
        }

        return true;
    }

    private bool CompleteXtermAppendAcknowledgement(long requestId, bool success)
    {
        TaskCompletionSource<bool>? acknowledgement;
        lock (_xtermAppendAckGate)
        {
            _xtermAppendAcknowledgements.TryGetValue(requestId, out acknowledgement);
        }

        return acknowledgement?.TrySetResult(success) == true;
    }

    private void FailPendingXtermAppendAcknowledgements()
    {
        TaskCompletionSource<bool>[] pending;
        lock (_xtermAppendAckGate)
        {
            pending = _xtermAppendAcknowledgements.Values.ToArray();
        }

        foreach (var acknowledgement in pending)
        {
            acknowledgement.TrySetResult(false);
        }
    }

    private Task<bool> SyncXtermScrollbackSizeAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed || _isVisualAppendSuspendedForMinimize)
            return Task.FromResult(false);
        return _scrollbackSetting.ApplyAsync(Math.Max(1_000, _viewModel.EffectiveXtermScrollbackSize),
            ApplyXtermScrollbackAsync);
    }

    private async Task<bool> ApplyXtermScrollbackAsync(int scrollbackSize)
    {
        try
        {
            // A tab can change its limit while a restore is in flight. Read back
            // in the same script so another request cannot replace this value.
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetScrollback?.({scrollbackSize}) ? window.serialMonitorGetScrollback() : 0;");
            if (IsClosingOrClosed) return false;
            var actualSize = JsonSerializer.Deserialize<int>(result);
            if (actualSize <= 0)
            {
                _viewModel.RecordXtermLayoutError("xterm scrollback update was rejected.");
                return false;
            }

            _viewModel.RecordXtermScrollbackApplied(actualSize);
            if (actualSize < scrollbackSize)
            {
                _viewModel.RecordXtermLayoutError(
                    $"xterm scrollback applied {actualSize:N0}, expected at least {scrollbackSize:N0}.");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm scrollback update failed: {ex.Message}");
            return false;
        }
    }

    private Task<bool> SyncXtermFontAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed || _isVisualAppendSuspendedForMinimize)
            return Task.FromResult(false);
        return _fontSetting.ApplyAsync((_viewModel.EffectiveXtermFontCssFamily, _viewModel.XtermFontSize),
            ApplyXtermFontAsync);
    }

    private async Task<bool> ApplyXtermFontAsync((string Family, int Size) font)
    {
        try
        {
            var fontFamilyJson = JsonSerializer.Serialize(font.Family);
            var fontSize = font.Size;
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetFont && window.serialMonitorSetFont({fontFamilyJson}, {fontSize});");
            if (TryParseScriptBoolean(result) == true)
            {
                return true;
            }

            ReportXtermLayoutError("xterm font update was rejected.");
            return false;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm font update failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> SyncXtermHexSelectionHintModeAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed)
        {
            return false;
        }

        try
        {
            var enabled = _viewModel.SelectedRxDisplayMode == RxDisplayMode.Hex
                ? "true"
                : "false";
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetHexSelectionHintEnabled && window.serialMonitorSetHexSelectionHintEnabled({enabled});");
            if (TryParseScriptBoolean(result) == true)
            {
                return true;
            }

            ReportXtermLayoutError("xterm HEX selection length hint mode update was rejected.");
            return false;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm HEX selection length hint mode update failed: {ex.Message}");
            return false;
        }
    }

    private async Task ScrollXtermToBottomAsync(string action, bool onlyIfFollowing = false)
    {
        if (!_isXtermReady || IsClosingOrClosed || _isVisualAppendSuspendedForMinimize)
        {
            return;
        }

        try
        {
            var script = onlyIfFollowing
                ? "window.serialMonitorScrollToBottomIfFollowing ? window.serialMonitorScrollToBottomIfFollowing() : false;"
                : "window.serialMonitorScrollToBottom ? window.serialMonitorScrollToBottom() : false;";
            var result = await ExecuteXtermScriptAsync(script);
            if (!IsClosingOrClosed) _viewModel.RecordAutoScrollAction(action, TryParseScriptBoolean(result));
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordAutoScrollError($"Auto Scroll failed: {ex.Message}");
        }
    }

    private async Task<bool> SyncXtermAutoScrollContextMenuAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed)
        {
            return false;
        }

        try
        {
            var enabled = _viewModel.IsAutoScrollEnabled ? "true" : "false";
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorSetAutoScrollEnabled && window.serialMonitorSetAutoScrollEnabled({enabled});");
            return TryParseScriptBoolean(result) == true;
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermContextMenuError($"Auto Scroll context menu sync failed: {ex.Message}");
            return false;
        }
    }

    private async Task<XtermScrollState?> GetXtermScrollStateAsync()
    {
        try
        {
            var result = await ExecuteXtermScriptAsync(
                "window.serialMonitorGetScrollState ? window.serialMonitorGetScrollState() : null;");
            if (string.IsNullOrWhiteSpace(result) || string.Equals(result.Trim(), "null", StringComparison.Ordinal))
            {
                return null;
            }

            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new XtermScrollState(
                TryGetBoolean(root, "ok") ?? false,
                TryGetInt(root, "viewportY") ?? 0,
                TryGetInt(root, "baseY") ?? 0,
                TryGetInt(root, "rows") ?? 0,
                TryGetBoolean(root, "atBottom") ?? true);
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm scroll state capture failed: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> RestoreXtermScrollStateAsync(XtermScrollState state)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                viewportY = state.ViewportY,
                baseY = state.BaseY,
                rows = state.Rows,
                atBottom = state.AtBottom
            });
            var result = await ExecuteXtermScriptAsync(
                $"window.serialMonitorRestoreScrollState ? window.serialMonitorRestoreScrollState({payload}) : false;");
            return TryParseScriptBoolean(result) == true;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm scroll restore failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> WaitForXtermAppendQueueIdleAsync(TimeSpan timeout, bool allowHidden = false,
        CancellationToken deadline = default)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < timeout)
        {
            if (IsClosingOrClosed || (!allowHidden && _isVisualAppendSuspendedForMinimize))
            {
                return false;
            }

            try
            {
                var result = await ExecuteXtermScriptAsync(
                    "window.serialMonitorGetAppendQueueState ? window.serialMonitorGetAppendQueueState() : { queueLength: 0, writing: false };",
                    deadline);
                using var document = JsonDocument.Parse(result);
                var root = document.RootElement;
                var queueLength = TryGetInt(root, "queueLength") ?? 0;
                var writing = TryGetBoolean(root, "writing") ?? false;
                if (queueLength <= 0 && !writing)
                {
                    return true;
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ReportXtermLayoutError($"xterm append queue wait failed: {ex.Message}");
                return false;
            }

            await Task.Delay(25, deadline);
        }

        ReportXtermLayoutError(
            $"xterm append queue did not become idle within {timeout.TotalSeconds:0.#} seconds.");
        return false;
    }

    private async Task<bool> DrainXtermForViewPauseAsync(CancellationToken cancellationToken)
    {
        // All pre-boundary records have already left the ViewModel queues when this is called.
        // Wait for their host-side batches, then take the append gate so an in-flight script and
        // the JavaScript append queue are both settled before the UI reports "Paused".
        while (Volatile.Read(ref _pendingLiveXtermLines) > 0)
        {
            await Task.Delay(10, cancellationToken);
        }

        await _xtermAppendGate.WaitAsync(cancellationToken);
        try
        {
            return await WaitForXtermAppendQueueIdleAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            _xtermAppendGate.Release();
        }
    }

    private static bool? TryParseScriptBoolean(string? scriptResult)
    {
        if (string.IsNullOrWhiteSpace(scriptResult))
        {
            return null;
        }

        if (bool.TryParse(scriptResult.Trim(), out var directValue))
        {
            return directValue;
        }

        try
        {
            using var document = JsonDocument.Parse(scriptResult);
            return document.RootElement.ValueKind == JsonValueKind.True
                ? true
                : document.RootElement.ValueKind == JsonValueKind.False
                    ? false
                    : null;
        }
        catch
        {
            return null;
        }
    }

    private static int? TryGetInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out var value)
                ? value
                : null;
    }

    private static bool? TryGetBoolean(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.True
            ? true
            : property.ValueKind == JsonValueKind.False
                ? false
                : null;
    }

    private async Task<bool> CancelPendingXtermWritesAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed)
        {
            return false;
        }

        try
        {
            var result = await ExecuteXtermScriptAsync(
                XtermScript.Cancel(Interlocked.Read(ref _nextXtermAppendRequestId)));
            return TryParseScriptBoolean(result) == true;
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm pending write cancellation failed: {ex.Message}");
            return false;
        }
    }

    private async Task ClearXtermAsync(long clearGeneration, long clearedThroughDisplayedLineCount)
    {
        try
        {
            if (!_isXtermReady || IsClosingOrClosed || IsXtermVisualAppendSuspended())
            {
                if (IsXtermVisualAppendSuspended())
                {
                    MarkXtermClearNeededAfterRestore();
                }

                return;
            }

            // Ask JavaScript to stop queuing restore chunks before waiting for the
            // append gate. The in-flight xterm write is allowed to finish so no stale
            // parser callback can append text after the clear is applied.
            await CancelPendingXtermWritesAsync();
            await _xtermAppendGate.WaitAsync();
            try
            {
                if (IsClosingOrClosed) return;
                if (IsXtermVisualAppendSuspended())
                {
                    MarkXtermClearNeededAfterRestore();
                    return;
                }

                if (clearGeneration != Interlocked.Read(ref _xtermRenderGeneration))
                {
                    return;
                }

                await ExecuteXtermScriptAsync("window.serialMonitorClear && window.serialMonitorClear();");
                if (IsClosingOrClosed) return;
                _xtermSyncedThroughDisplayedLineCount = clearedThroughDisplayedLineCount;
                _viewModel.RecordRenderedSequenceState(
                    clearedThroughDisplayedLineCount,
                    Math.Max(0, _viewModel.Log.DisplayedLineCount - clearedThroughDisplayedLineCount));
            }
            catch (Exception ex)
            {
                if (IsClosingOrClosed) return;
                _viewModel.RecordXtermAppendError($"xterm clear failed: {ex.Message}");
                QueueFullXtermRerender("xterm clear failed", debounce: false);
            }
            finally
            {
                _xtermAppendGate.Release();
            }
        }
        finally
        {
            CompleteXtermClearBarrier(clearGeneration);
        }
    }

    private async Task FitXtermAsync()
    {
        if (!_isXtermReady || IsClosingOrClosed || _isVisualAppendSuspendedForMinimize || _isInspectorResizeDragging)
        {
            return;
        }

        try
        {
            await ExecuteXtermScriptAsync("window.serialMonitorRequestFit && window.serialMonitorRequestFit();");
            if (!IsClosingOrClosed) _viewModel.RecordXtermFitResizeSuccess();
        }
        catch (Exception ex)
        {
            ReportXtermLayoutError($"xterm fit failed: {ex.Message}");
        }
    }

    private void QueueXtermFit()
    {
        if (_xtermFitDispatchQueued || IsClosingOrClosed || _isInspectorResizeDragging)
        {
            return;
        }

        // Keep one active WebView call and only the latest follow-up. Clearing a
        // queued flag before awaiting the browser allowed resize bursts to pile up
        // concurrent calls when reflow of a large history made the browser slow.
        _xtermFitDispatchQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _xtermFitDispatchQueued = false;
            if (IsClosingOrClosed) return;
            _xtermFitOperation ??= new LatestRequestAsyncOperation<bool>(async (_, token) =>
            {
                await Task.Delay(50, token);
                await FitXtermAsync();
            }, _xtermSearchCancellation.Token);
            _ = _xtermFitOperation.RunAsync(true);
        })) _xtermFitDispatchQueued = false;
    }

    private async Task SearchXtermAsync(XtermSearchRequest request, CancellationToken cancellationToken)
    {
        if (IsClosingOrClosed || _isVisualAppendSuspendedForMinimize ||
            !_viewModel.IsCurrentXtermSearchRequest(request))
        {
            return;
        }

        if (!_isXtermReady)
        {
            _viewModel.RecordXtermSearchError("xterm search failed: terminal is not ready.");
            return;
        }

        CancellationTokenSource? searchTimeoutCancellation = null;
        await _xtermAppendGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsClosingOrClosed || !_viewModel.IsCurrentXtermSearchRequest(request))
            {
                return;
            }
            searchTimeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            searchTimeoutCancellation.CancelAfter(XtermSearchTimeout);
            var searchCancellationToken = searchTimeoutCancellation.Token;
            var payload = JsonSerializer.Serialize(new
            {
                requestId = request.RequestId,
                text = request.SearchText,
                caseSensitive = request.IsCaseSensitive,
                direction = request.Direction,
                resultIndex = request.ResultIndex,
                targetLineId = request.TargetLineId?.ToString(CultureInfo.InvariantCulture),
                targetPayloadOffset = request.TargetPayloadOffset,
                targetPayloadStart = request.TargetPayloadStart,
                matchLength = request.MatchLength,
                expectedText = request.ExpectedText,
                occurrenceInLine = request.OccurrenceInLine,
                tabsBeforeMatch = request.TabsBeforeMatch,
                tabsBeforeMatchEnd = request.TabsBeforeMatchEnd,
                terminalSessionId = request.TerminalSessionId,
                terminalSnapshotId = request.TerminalSnapshotId
            });
            var searchStopwatch = Stopwatch.StartNew();
            var resultJson = await XtermLogWebView.ExecuteScriptAsync(
                    $"window.serialMonitorSearch ? window.serialMonitorSearch({payload}) : {{ ok: false, found: false, error: 'xterm search bridge is not available' }};")
                .AsTask(searchCancellationToken);
            searchStopwatch.Stop();

            if (IsClosingOrClosed || !_viewModel.IsCurrentXtermSearchRequest(request))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(resultJson))
            {
                _viewModel.RecordXtermSearchError("xterm search failed: empty bridge response.");
                return;
            }

            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ok", out var okElement) ||
                !okElement.GetBoolean())
            {
                var error = root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("error", out var errorElement)
                        ? errorElement.GetString()
                        : "invalid bridge response";
                _viewModel.RecordXtermSearchError($"xterm search failed: {error}");
                return;
            }

            var found = root.TryGetProperty("found", out var foundElement) &&
                foundElement.ValueKind == JsonValueKind.True;
            if (found)
            {
                _viewModel.IsAutoScrollEnabled = false;
            }
            _viewModel.RecordXtermSearchResult(found, searchStopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (searchTimeoutCancellation?.IsCancellationRequested == true)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordXtermSearchError(
                $"xterm search timed out after {XtermSearchTimeout.TotalSeconds:0.#} seconds; the selection request was discarded.");
        }
        catch (Exception ex)
        {
            if (!IsClosingOrClosed) _viewModel.RecordXtermSearchError($"xterm search failed: {ex.Message}");
        }
        finally
        {
            searchTimeoutCancellation?.Dispose();
            _xtermAppendGate.Release();
        }
    }

    private void XtermLogWebView_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_isInspectorResizeDragging)
        {
            return;
        }

        QueueXtermFit();
    }

    private void UpdateEventStatisticsVisibility()
    {
        if (_viewModel is null || IsClosingOrClosed) return;
        var visible = !_backgroundTab && InspectorPanel.Visibility == Visibility.Visible &&
            ReferenceEquals(InspectorTabView.SelectedItem, EventsTabViewItem);
        if (_viewModel.EventStatistics.IsVisible == visible) return;
        _viewModel.EventStatistics.IsVisible = visible;
        if (visible) _viewModel.RefreshEventStatistics();
    }

    private void InspectorTabView_Loaded(object sender, RoutedEventArgs args)
    {
        UpdateEventStatisticsVisibility();
        var contentPresenter = FindVisualDescendant<ContentPresenter>(
            InspectorTabView,
            "TabContentPresenter");
        if (contentPresenter is null)
        {
            return;
        }

        contentPresenter.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        contentPresenter.VerticalContentAlignment = VerticalAlignment.Stretch;
    }

    private void ApplyHexGroupTimeout_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        _viewModel.ApplyHexGroupTimeoutDraft();
    }

    private void HexGroupTimeoutTextBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsClosingOrClosed || !AppShortcuts.Matches(AppShortcutAction.EditorConfirm, args.Key))
        {
            return;
        }

        args.Handled = true;
        _viewModel.ApplyHexGroupTimeoutDraft();
    }

    private async void SearchResultsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        try
        {
            var searchResult = SearchResultsListView.SelectedItem as VisibleSearchResult;
            if (args.OriginalSource is FrameworkElement element &&
                element.DataContext is VisibleSearchResult sourceResult)
            {
                searchResult = sourceResult;
            }

            if (searchResult is null)
            {
                return;
            }

            SearchResultsListView.SelectedItem = searchResult;
            await _viewModel.JumpToSearchResultAsync(searchResult);
            args.Handled = true;
        }
        catch (Exception ex)
        {
            _viewModel.RecordXtermSearchError($"Search result jump failed: {ex.Message}");
        }
    }

    private void InspectorTabView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        try
        {
            UpdateEventStatisticsVisibility();
            if (ReferenceEquals(InspectorTabView.SelectedItem, RulesTabViewItem))
            {
                InspectorTabView.UpdateLayout();
                RulesTabViewItem.UpdateLayout();
            }

            QueueXtermFit();
        }
        catch (Exception ex)
        {
            _viewModel.RecordInspectorTabLayoutError($"Inspector tab layout failed: {ex.Message}");
        }
    }

    private void UpdateStatusButton_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed || _backgroundTab || !CanShowInspector) return;
        if (_splitMode)
        {
            if (!_host.ShowSplitTools(this)) return;
        }
        else if (_isInspectorCollapsed) ToggleInspectorCollapsed();
        InspectorTabView.SelectedItem = AboutTabViewItem;
        UpdateCheckButton.Focus(FocusState.Programmatic);
    }

    private void FooterCopyStatusMenuItem_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.CopyStatusCommand.Execute(null);
    }

    private async void SearchResultsListView_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!AppShortcuts.Matches(AppShortcutAction.ListActivate, args.Key))
        {
            return;
        }

        args.Handled = true;
        try
        {
            await _viewModel.JumpToSearchResultAsync(_viewModel.SelectedSearchResult);
        }
        catch (Exception ex)
        {
            _viewModel.RecordXtermSearchError($"Search result jump failed: {ex.Message}");
        }
    }

    private async void Root_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsClosingOrClosed) { args.Handled = true; return; }
        if (_backgroundTab || args.Handled) return;
        if (IsWebViewSource(args.OriginalSource))
        {
            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.GoTo, args.Key))
        {
            args.Handled = true;
            await OpenLogNavigationAsync();
            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.SearchFocus, args.Key))
        {
            args.Handled = true;
            FocusSearchBox("window");
            return;
        }

        if (IsSearchBoxSource(args.OriginalSource))
        {
            return;
        }

        if (IsTextInputSource(args.OriginalSource))
        {
            return;
        }

        if (TryHandleSearchNavigationShortcut(args, "window"))
        {
            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.Marker, args.Key))
        {
            args.Handled = true;
            await _viewModel.AddDefaultMarkerAsync();
            return;
        }

        var shortcutText = SavedCommandShortcut.CreateText(args.Key);
        if (string.IsNullOrWhiteSpace(shortcutText) || !shortcutText.Contains('+'))
        {
            return;
        }

        args.Handled = true;
        await ExecuteSavedCommandShortcutAsync(shortcutText);
    }

    private async void SearchTextBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (AppShortcuts.Matches(AppShortcutAction.SearchCase, args.Key))
        {
            _viewModel.IsSearchCaseSensitive = !_viewModel.IsSearchCaseSensitive;
            args.Handled = true;
            return;
        }
        if (AppShortcuts.Matches(AppShortcutAction.SearchWord, args.Key))
        {
            _viewModel.IsSearchWholeWord = !_viewModel.IsSearchWholeWord;
            args.Handled = true;
            return;
        }
        if (AppShortcuts.Matches(AppShortcutAction.SearchRegex, args.Key))
        {
            _viewModel.IsSearchRegularExpression = !_viewModel.IsSearchRegularExpression;
            args.Handled = true;
            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.SearchFocus, args.Key))
        {
            args.Handled = true;
            FocusSearchBox("search box");
            return;
        }

        var previousHistory = AppShortcuts.Matches(AppShortcutAction.HistoryPrevious, args.Key);
        if (previousHistory || AppShortcuts.Matches(AppShortcutAction.HistoryNext, args.Key))
        {
            args.Handled = true;
            if (_viewModel.RecallSearchHistory(previousHistory ? -1 : 1))
            {
                SearchTextBox.Select(SearchTextBox.Text.Length, 0);
            }

            return;
        }

        if (TryHandleSearchNavigationShortcut(args, "search box"))
        {
            return;
        }

        var previousSearch = AppShortcuts.Matches(AppShortcutAction.SearchSubmitPrevious, args.Key);
        if (!previousSearch && !AppShortcuts.Matches(AppShortcutAction.SearchSubmitNext, args.Key))
        {
            return;
        }

        args.Handled = true;
        await _viewModel.SearchFromInputAsync(
            previous: previousSearch,
            source: "search box");
    }

    private void HandleSearchShortcut(string? action, string source)
    {
        if (IsClosingOrClosed)
        {
            return;
        }

        switch (action)
        {
            case "focus":
                FocusSearchBox(source);
                break;
            case "previous":
                ShowLogSearch();
                _ = _viewModel.FindPreviousFromShortcutAsync(source);
                break;
            case "next":
                ShowLogSearch();
                _ = _viewModel.FindNextFromShortcutAsync(source);
                break;
            default:
                _viewModel.RecordXtermSearchError($"Unknown search shortcut action: {action ?? "(null)"}");
                break;
        }
    }

    private bool TryHandleSearchNavigationShortcut(KeyRoutedEventArgs args, string source)
    {
        var previous = AppShortcuts.Matches(AppShortcutAction.SearchPrevious, args.Key);
        if (!previous && !AppShortcuts.Matches(AppShortcutAction.SearchNext, args.Key))
        {
            return false;
        }

        args.Handled = true;
        ShowLogSearch();
        if (previous)
        {
            _ = _viewModel.FindPreviousFromShortcutAsync(source);
            return true;
        }

        _ = _viewModel.FindNextFromShortcutAsync(source);
        return true;
    }

    internal void FocusSearchBox(string source)
    {
        ShowLogSearch();
        // The first reveal needs a layout pass before WinUI can focus the text box.
        // Let the invoking button finish handling the click first.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsClosingOrClosed || _backgroundTab || SearchBar.Visibility != Visibility.Visible) return;
            SearchBar.UpdateLayout();
            LogToolbarScrollViewer.ChangeView(0, null, null, true);
            if (!SearchTextBox.Focus(FocusState.Programmatic)) return;
            SearchTextBox.SelectAll();
            _viewModel.RecordSearchFocusShortcut(source);
        });
    }

    private async void SaveLogHistory_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        await _viewModel.ExportLogHistoryAsync(suggestedName => DestinationPicker.PickLogAsync(
            WinRT.Interop.WindowNative.GetWindowHandle(_host),
            suggestedName,
            UiText.Get("LogHistoryPickerTitle", "Export logs"),
            UiText.Get("LogHistoryFileType", "Serial log"),
            UiText.Get("LogHistoryExportAction", "Export")));
    }

    private async void BrowseLogFolder_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed || !_viewModel.CanEditLogSaveDirectory) return;
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add("*");

            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_host);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);

            var folder = await picker.PickSingleFolderAsync();
            if (IsClosingOrClosed) return;
            await _viewModel.SetLogSaveDirectoryFromPickerAsync(folder?.Path);
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordSaveDirectoryBrowseError($"Browse log folder failed: {ex.Message}");
        }
    }

    private async void BrowseCuteBackgroundImage_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed || !_viewModel.CanEditBackgroundPresets) return;
        var presetNumber = _viewModel.SelectedBackgroundPreset;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            foreach (var extension in BackgroundImageStore.Extensions)
                picker.FileTypeFilter.Add(extension);

            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(_host);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);

            var file = await picker.PickSingleFileAsync();
            if (IsClosingOrClosed) return;
            await _viewModel.SetCuteBackgroundImagePathFromPickerAsync(file?.Path, presetNumber);
        }
        catch (Exception ex)
        {
            if (IsClosingOrClosed) return;
            _viewModel.RecordCuteBackgroundLoadResult(fileExists: false, loaded: false, $"Browse background image failed: {ex.Message}");
        }
    }

    private void CommandHistoryFlyout_Opening(object sender, object args)
    {
        if (_viewModel.Commands.FilteredCommandHistory.Count > 0 && CommandHistoryListView.SelectedItem is null)
        {
            CommandHistoryListView.SelectedIndex = 0;
        }
    }

    private void CommandHistoryListView_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is CommandHistoryEntry entry)
        {
            SelectHistoryCommand(entry);
        }
    }

    private async void CommandHistoryListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        await SendSelectedHistoryCommandAsync();
    }

    private async void CommandHistoryListView_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (AppShortcuts.Matches(AppShortcutAction.EditorConfirm, args.Key))
        {
            args.Handled = true;
            await SendSelectedHistoryCommandAsync();
        }
    }

    private void SelectHistoryCommand(CommandHistoryEntry entry)
    {
        _viewModel.SelectCommandHistoryEntry(entry);
        CommandTextBox.Focus(FocusState.Programmatic);
        CommandTextBox.SelectionStart = CommandTextBox.Text.Length;
    }

    private async Task SendSelectedHistoryCommandAsync()
    {
        if (CommandHistoryListView.SelectedItem is not CommandHistoryEntry entry)
        {
            return;
        }

        await _viewModel.SendCommandHistoryEntryAsync(entry);
        CommandHistoryFlyout.Hide();
        CommandTextBox.Focus(FocusState.Programmatic);
        CommandTextBox.SelectionStart = CommandTextBox.Text.Length;
    }

    private async Task<bool> ExecuteSavedCommandShortcutAsync(string? shortcutText)
    {
        if (string.IsNullOrWhiteSpace(shortcutText))
        {
            return false;
        }

        return await _viewModel.SendSavedCommandShortcutAsync(shortcutText);
    }

    private async void AddLogRule_Click(object sender, RoutedEventArgs args)
    {
        var rule = await ShowLogRuleDialogAsync(
            UiText.Get("RuleAddTitle", "Add log rule"),
            new LogRule
            {
                UseForEvent = false,
                UseForHighlight = true,
                UseAsViewFilter = false,
                ForegroundColor = "Green",
                Priority = 10,
                MatchDirection = HighlightMatchDirection.RxOnly
            });
        if (rule is not null)
        {
            _viewModel.AddLogRule(rule);
        }
    }

    private async Task EditSelectedLogRuleAsync()
    {
        if (_viewModel.SelectedLogRule is null)
        {
            return;
        }

        var target = _viewModel.SelectedLogRule;
        var rule = await ShowLogRuleDialogAsync(UiText.Get("RuleEditTitle", "Edit log rule"), CloneLogRule(target));
        if (rule is not null && target == _viewModel.SelectedLogRule)
        {
            _viewModel.ReplaceSelectedLogRule(rule);
        }
    }

    private async Task DeleteSelectedLogRuleAsync()
    {
        if (_viewModel.SelectedLogRule is null)
        {
            return;
        }

        var target = _viewModel.SelectedLogRule;
        if (await ConfirmDeleteAsync(
                UiText.Get("RuleDeleteTitle", "Delete log rule"),
                UiText.Format(
                    "DeleteLogRuleConfirmation",
                    "Delete log rule '{0}'?",
                    target.Name)) && target == _viewModel.SelectedLogRule)
        {
            _viewModel.DeleteSelectedLogRule();
        }
    }

    private async void EditLogRuleRow_Click(object sender, RoutedEventArgs args)
    {
        SelectLogRuleFromSender(sender);
        await EditSelectedLogRuleAsync();
    }

    private async void LogRuleListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        try
        {
            if (IsRuleInlineActionSource(args.OriginalSource as DependencyObject))
            {
                return;
            }

            var rule = FindLogRuleListItem(args.OriginalSource as DependencyObject);
            if (rule is null)
            {
                return;
            }

            _viewModel.SelectedLogRule = rule;
            LogRuleListView.SelectedItem = rule;
            args.Handled = true;
            await EditSelectedLogRuleAsync();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.LogRuleListView_DoubleTapped", ex);
        }
    }

    private LogRule? FindLogRuleListItem(DependencyObject? source)
    {
        var current = source;
        while (current is not null && current != LogRuleListView)
        {
            if (current is ListViewItem item)
            {
                return item.Content as LogRule ?? item.DataContext as LogRule;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private bool IsRuleInlineActionSource(DependencyObject? source)
    {
        var current = source;
        while (current is not null && current != LogRuleListView)
        {
            if (current is Button or CheckBox)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void DeleteLogRuleRow_Click(object sender, RoutedEventArgs args)
    {
        SelectLogRuleFromSender(sender);
        await DeleteSelectedLogRuleAsync();
    }

    private void LogRuleInlineClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: LogRule rule })
        {
            if (sender is CheckBox checkBox)
            {
                switch (checkBox.Tag?.ToString())
                {
                    case "Case":
                        rule.CaseSensitive = checkBox.IsChecked == true;
                        break;
                    case "Event":
                        rule.UseForEvent = checkBox.IsChecked == true;
                        break;
                    case "Highlight":
                        rule.UseForHighlight = checkBox.IsChecked == true;
                        break;
                    case "Filter":
                        rule.UseAsViewFilter = checkBox.IsChecked == true;
                        break;
                    default:
                        rule.Enabled = checkBox.IsChecked == true;
                        break;
                }
            }

            _viewModel.SelectedLogRule = rule;
            if (sender is CheckBox && _viewModel.SerialTab is not null)
            {
                _viewModel.UpdateRuleOptionsInTab(rule);
                return;
            }
            _viewModel.ApplyLogRuleChangesFromUi($"Updated log rule: {rule.Name}");
        }
    }

    private void LogRuleColorButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Views.RuleColorButton button || button.DataContext is not LogRule rule)
        {
            _viewModel.RecordRuleColorChangeError("Color menu could not identify the selected log rule.");
            return;
        }

        _viewModel.SelectedLogRule = rule;
        LogRuleListView.SelectedItem = rule;

        button.ShowPalette(rule, _viewModel.HighlightColorPresets, (color, background) =>
            _viewModel.UpdateLogRuleColorFromUi(rule, color, background));
    }

    private void SelectLogRuleFromSender(object sender)
    {
        if (sender is FrameworkElement { DataContext: LogRule rule })
        {
            _viewModel.SelectedLogRule = rule;
            LogRuleListView.SelectedItem = rule;
        }
    }

    private async void AddSavedCommand_Click(object sender, RoutedEventArgs args)
    {
        var command = await ShowSavedCommandDialogAsync(UiText.Get("QuickCommandAddTitle", "Add quick command"), new TxCommand());
        if (command is not null)
        {
            _viewModel.AddSavedCommand(command);
        }
    }

    private void SavedCommand_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: TxCommand command } target)
        {
            return;
        }

        // Keep the menu on the enabled wrapper so commands remain editable while TX is disabled.
        var menu = new MenuFlyout();
        var editItem = new MenuFlyoutItem
        {
            Text = UiText.Get("QuickCommandEditMenuText", "Edit…"),
            Tag = command
        };
        editItem.Click += EditSavedCommand_Click;
        menu.Items.Add(editItem);
        var deleteItem = new MenuFlyoutItem
        {
            Text = UiText.Get("QuickCommandDeleteMenuText", "Delete…"),
            Tag = command
        };
        deleteItem.Click += DeleteSavedCommand_Click;
        menu.Items.Add(deleteItem);

        if (args.TryGetPosition(target, out var position))
        {
            menu.ShowAt(target, new FlyoutShowOptions { Position = position });
        }
        else
        {
            menu.ShowAt(target);
        }

        args.Handled = true;
    }

    private async void EditSavedCommand_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: TxCommand source })
        {
            return;
        }

        var command = await ShowSavedCommandDialogAsync(UiText.Get("QuickCommandEditTitle", "Edit quick command"), source);
        if (command is not null)
        {
            _viewModel.ReplaceSavedCommand(source, command);
        }
    }

    private async void DeleteSavedCommand_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: TxCommand source })
        {
            return;
        }

        if (await ConfirmDeleteAsync(
                UiText.Get("QuickCommandDeleteTitle", "Delete quick command"),
                UiText.Format(
                    "DeleteSavedCommandConfirmation",
                    "Delete saved command '{0}'?",
                    source.Name)))
        {
            _viewModel.DeleteSavedCommand(source);
        }
    }

    private async void ShowSequenceAiGuide_Click(object sender, RoutedEventArgs args)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(
            status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var content = new StackPanel { Spacing = 12, MaxWidth = 420 };
        content.Children.Add(new TextBlock
        {
            Text = UiText.Get("SequenceTipsBody", "Copy the prompt and JSON template into your AI chat. Describe device commands, response patterns, check windows, post-send delays and repeats. Save the result as UTF-8 JSON and load it from Sequence options."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });
        content.Children.Add(status);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = UiText.Get("SequenceTipsTitle", "Create sequences with AI"),
            Content = new ScrollViewer { Content = content, MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = UiText.Get("SequenceTipsCopy", "Copy AI prompt + JSON template"),
            CloseButtonText = UiText.Get("SequenceTipsClose", "Close"),
            DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            CopySequenceAiPrompt(status);
        };
        try { await ShowWindowDialogAsync(dialog); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("ShowSequenceAiGuide", ex); }
    }

    private void CopySequenceAiPrompt(TextBlock status)
    {
        try
        {
            var prompt = UiText.Get("SequenceAiPrompt", "Create one GUI import JSON using _manual. Confirm actual commands, modes, endings, post-TX delays, response patterns, check windows and repeats. Use FormatVersion 1 for TX only; change to 3 for RX Check. In v3 use Kind Tx/RxCheck; RX requires empty CommandText and a separate RxPattern. RX waits the full DelayAfterMs by default. Optional RX-only DelayAfterMatchMs advances that many ms after a match (both 0..7200000). A miss adds no delay. HEX ?? matches one byte. Do not invent commands or legacy ResponseCheck fields. CLI/MCP supports only TX steps with its existing CaptureMs/Expect semantics, without HEX expectation wildcards; GUI import JSON is not its save API schema. Return only valid JSON.");
            var template = CommandSequenceFileService.Serialize(new CommandSequence
            {
                Name = "My sequence",
                RepeatCount = 1
            });
            var package = new DataPackage();
            package.SetText(prompt + Environment.NewLine + Environment.NewLine + template);
            Clipboard.SetContent(package);
            status.Text = UiText.Get("SequenceTipsCopied", "Copied. Paste into your AI chat.");
        }
        catch (Exception)
        {
            status.Text = UiText.Get("SequenceTipsCopyFailed", "Could not copy. Please try again.");
        }
    }

    private async void LoadCommandSequences_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_host));
            var files = await picker.PickMultipleFilesAsync();
            await _viewModel.LoadCommandSequenceFilesAsync(files.Select(file => file.Path).ToArray());
        }
        catch (Exception ex) { _viewModel.RecordSequenceFilePickerError($"Load sequence files failed: {ex.Message}"); }
    }

    private async void ExportCommandSequence_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.SelectedCommandSequence is not { } selected) return;
        var snapshot = CloneCommandSequence(selected);
        try
        {
            var safeName = string.Concat(snapshot.Name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = string.IsNullOrWhiteSpace(safeName) ? "sequence" : safeName,
                DefaultFileExtension = ".json"
            };
            picker.FileTypeChoices.Add("Sequence JSON", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_host));
            var file = await picker.PickSaveFileAsync();
            if (file is not null) await _viewModel.ExportCommandSequenceFileAsync(file.Path, snapshot);
        }
        catch (Exception ex) { _viewModel.RecordSequenceFilePickerError($"Export sequence failed: {ex.Message}"); }
    }

    private async void AddCommandSequence_Click(object sender, RoutedEventArgs args)
    {
        var sequence = await ShowCommandSequenceDialogAsync(UiText.Get("SequenceAddTitle", "Add sequence"), new CommandSequence());
        if (sequence is not null)
        {
            _viewModel.AddCommandSequence(sequence);
        }
    }

    private void SequenceRepeatCountTextBox_BeforeTextChanging(
        TextBox sender,
        TextBoxBeforeTextChangingEventArgs args)
    {
        args.Cancel = args.NewText.Length > 0 &&
            (!int.TryParse(args.NewText, NumberStyles.None, CultureInfo.InvariantCulture, out var repeatCount) ||
             repeatCount is < CommandSequence.MinRepeatCount or > CommandSequence.MaxRepeatCount);
    }

    private void SequenceRepeatCountTextBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_viewModel.CanEditCommandSequences && sender is TextBox textBox &&
            _viewModel.SelectedCommandSequence is { } sequence &&
            int.TryParse(textBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var repeatCount) &&
            repeatCount is >= CommandSequence.MinRepeatCount and <= CommandSequence.MaxRepeatCount)
        {
            if (sequence.RepeatCount != repeatCount)
            {
                sequence.RepeatCount = repeatCount;
                _viewModel.TabGroup?.Publish(_viewModel, LibraryPart.Sequences);
            }
        }
    }

    private void SequenceRepeatCountTextBox_LostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is not TextBox textBox ||
            _viewModel.SelectedCommandSequence is not { } sequence)
        {
            return;
        }

        if (!int.TryParse(textBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var repeatCount) ||
            repeatCount is < CommandSequence.MinRepeatCount or > CommandSequence.MaxRepeatCount)
        {
            textBox.Text = Math.Clamp(
                    sequence.RepeatCount,
                    CommandSequence.MinRepeatCount,
                    CommandSequence.MaxRepeatCount)
                .ToString(CultureInfo.InvariantCulture);
        }
    }

    private async void EditCommandSequence_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.SelectedCommandSequence is not { } target)
        {
            return;
        }

        var sequence = await ShowCommandSequenceDialogAsync(UiText.Get("SequenceEditTitle", "Edit sequence"), CloneCommandSequence(target));
        if (sequence is not null)
        {
            _viewModel.ReplaceSelectedCommandSequence(target, sequence);
        }
    }

    private void DuplicateCommandSequence_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.DuplicateSelectedCommandSequence();
    }

    private void DuplicateCommandSequenceStep_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.DuplicateSelectedCommandSequenceStep();
    }

    private void CommandSequenceStepEnabled_Click(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: CommandSequenceStep step } checkBox)
        {
            _viewModel.SetCommandSequenceStepEnabled(step, checkBox.IsChecked == true);
        }
    }

    private async void DeleteCommandSequence_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.SelectedCommandSequence is not { } target)
        {
            return;
        }

        if (await ConfirmDeleteAsync(
                UiText.Get("SequenceDeleteTitle", "Delete sequence"),
                UiText.Format(
                    "DeleteSequenceConfirmation",
                    "Delete sequence '{0}'?",
                    target.Name)))
        {
            _viewModel.DeleteSelectedCommandSequence(target);
        }
    }

    private async void AddCommandSequenceStep_Click(object sender, RoutedEventArgs args) =>
        await AddCommandSequenceStepAsync(CommandSequenceStepKind.Tx);

    private async void AddCommandSequenceRxStep_Click(object sender, RoutedEventArgs args) =>
        await AddCommandSequenceStepAsync(CommandSequenceStepKind.RxCheck);

    private async Task AddCommandSequenceStepAsync(CommandSequenceStepKind kind)
    {
        if (_viewModel.SelectedCommandSequence is not { } target) return;
        var source = new CommandSequenceStep { Kind = kind, DelayAfterMs = kind == CommandSequenceStepKind.RxCheck ? 1000 : 300 };
        var dialog = new SerialMonitor.WinUI.Views.SequenceStepDialog(source,
            _viewModel.GetSequenceStepInputMode(), _viewModel.SelectedTxSendMode) { XamlRoot = Root.XamlRoot };
        dialog.Title = SharedEditTitle(dialog.Title?.ToString() ?? "시퀀스 단계",
            v => v.CommandSequences.Any(c => c.Name == _viewModel.SelectedCommandSequenceName));
        if (await ShowWindowDialogAsync(dialog) == ContentDialogResult.Primary && dialog.Result is { } step)
            _viewModel.AddCommandSequenceStep(target, step);
    }

    private async Task EditSelectedCommandSequenceStepAsync()
    {
        if (!_viewModel.CanEditSelectedCommandSequenceStep || _viewModel.SelectedCommandSequence is not { } target ||
            _viewModel.SelectedCommandSequenceStep is not { } targetStep)
        {
            return;
        }

        var step = await ShowCommandSequenceStepDialogAsync("Edit sequence step", CloneCommandSequenceStep(targetStep));
        if (step is not null)
        {
            _viewModel.ReplaceSelectedCommandSequenceStep(target, targetStep, step);
        }
    }

    private async void EditCommandSequenceStepRow_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: CommandSequenceStep step } ||
            _viewModel.SelectedCommandSequence?.Steps.Contains(step) != true) return;
        _viewModel.SelectedCommandSequenceStep = step;
        CommandSequenceStepListView.SelectedItem = step;

        await EditSelectedCommandSequenceStepAsync();
    }

    private void CommandSequenceStepListView_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        _sequenceStepDrag = null;
        if (!_viewModel.CanEditSelectedCommandSequence ||
            _viewModel.SelectedCommandSequence is not { } sequence ||
            args.Items.Count != 1 || args.Items[0] is not CommandSequenceStep step ||
            !sequence.Steps.Contains(step))
        {
            args.Cancel = true;
            return;
        }

        _sequenceStepDrag = (sequence, step, sequence.Steps.IndexOf(step));
    }

    private void CommandSequenceStepListView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var drag = _sequenceStepDrag;
        _sequenceStepDrag = null;
        if (drag is { } state &&
            _viewModel.CompleteCommandSequenceStepReorder(state.Sequence, state.Step, state.OriginalIndex))
        {
            CommandSequenceStepListView.SelectedItem = state.Step;
        }
    }

    private async void CommandSequenceStepListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        try
        {
            if (!_viewModel.CanEditCommandSequences)
            {
                return;
            }

            var current = args.OriginalSource as DependencyObject;
            while (current is not null && current != CommandSequenceStepListView)
            {
                if (current is Button or CheckBox)
                {
                    return;
                }

                if (current is ListViewItem { Content: CommandSequenceStep step })
                {
                    _viewModel.SelectedCommandSequenceStep = step;
                    CommandSequenceStepListView.SelectedItem = step;
                    args.Handled = true;
                    await EditSelectedCommandSequenceStepAsync();
                    return;
                }

                current = VisualTreeHelper.GetParent(current);
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("MainWindow.CommandSequenceStepListView_DoubleTapped", ex);
        }
    }

    private async void DeleteCommandSequenceStep_Click(object sender, RoutedEventArgs args)
    {
        if (!_viewModel.CanEditSelectedCommandSequenceStep || _viewModel.SelectedCommandSequence is not { } target ||
            _viewModel.SelectedCommandSequenceStep is not { } targetStep)
        {
            return;
        }

        if (await ConfirmDeleteAsync(
                UiText.Get("StepDeleteTitle", "Delete sequence step"),
                UiText.Format(
                    "DeleteSequenceStepConfirmation",
                    "Delete sequence step '{0}'?",
                    targetStep.DisplayName)))
        {
            _viewModel.DeleteSelectedCommandSequenceStep(target, targetStep);
        }
    }

    private void DeleteCommandSequenceStepRow_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: CommandSequenceStep step } ||
            _viewModel.SelectedCommandSequence?.Steps.Contains(step) != true) return;
        _viewModel.SelectedCommandSequenceStep = step;
        CommandSequenceStepListView.SelectedItem = step;

        DeleteCommandSequenceStep_Click(sender, args);
    }

    private void MoveCommandSequenceStepUp_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.MoveSelectedCommandSequenceStep(-1);
    }

    private void MoveCommandSequenceStepDown_Click(object sender, RoutedEventArgs args)
    {
        _viewModel.MoveSelectedCommandSequenceStep(1);
    }

    private async Task<LogRule?> ShowLogRuleDialogAsync(string title, LogRule source)
    {
        var dialog = new Views.LogRuleDialog(source, _viewModel.HighlightColorPresets, _viewModel.CommandSequences)
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = SharedEditTitle(title, v => v.LogRules.Any(r => r.TabRuleId == source.TabRuleId && r.Enabled))
        };
        return await ShowWindowDialogAsync(dialog) == ContentDialogResult.Primary ? dialog.Rule : null;
    }

    private async Task<EventRule?> ShowEventRuleDialogAsync(string title, EventRule source)
    {
        var nameBox = CreateDialogTextBox(source.Name, "e.g. ERROR");
        var keywordBox = CreateDialogTextBox(source.Keyword, "ERROR or 49 4E");
        var enabledBox = new CheckBox { Content = "Enabled", IsChecked = source.Enabled };
        var caseBox = new CheckBox { Content = "Case sensitive", IsChecked = source.CaseSensitive };
        var modeBox = CreateLogRuleModeComboBox(source.Mode);
        var directionBox = CreateEnumComboBox(source.MatchDirection);
        var trayNotificationBox = new CheckBox { Content = "Tray", IsChecked = source.TrayNotificationEnabled };
        var soundNotificationBox = new CheckBox { Content = "Sound", IsChecked = source.SoundNotificationEnabled };
        var popupNotificationBox = new CheckBox { Content = "Popup", IsChecked = source.PopupNotificationEnabled };
        var notificationCooldownBox = CreateDialogTextBox(
            RuleNotificationLimits.ClampCooldown(source.NotificationCooldownSeconds).ToString(CultureInfo.InvariantCulture),
            "30");
        var errorText = CreateDialogErrorText();
        AppToolTipService.SetToolTip(modeBox, UiText.Get(
            "RuleModeToolTip",
            "The rule runs only in the selected app mode. Terminal matches decoded text; HEX matches raw bytes."));
        AppToolTipService.SetToolTip(caseBox, UiText.Get(
            "RuleCaseToolTip",
            "Case-sensitive Terminal matching. Ignored when Mode is HEX."));
        AppToolTipService.SetToolTip(notificationCooldownBox, UiText.Get(
            "RuleNotificationCooldownToolTip",
            "Seconds between notifications for this rule (5-86400). Default: 30 seconds."));

        var panel = CreateDialogPanel();
        panel.Children.Add(CreateDialogField(UiText.Get("DialogName", "Name"), nameBox));
        panel.Children.Add(CreateDialogField("Keyword", keywordBox));
        panel.Children.Add(CreateDialogField("Mode", modeBox));
        panel.Children.Add(CreateDialogField("Direction", directionBox));
        panel.Children.Add(CreateInlineDialogRow(enabledBox, caseBox));
        panel.Children.Add(CreateInlineDialogRow(trayNotificationBox, soundNotificationBox, popupNotificationBox));
        panel.Children.Add(CreateDialogField("Notify cooldown (sec)", notificationCooldownBox));
        panel.Children.Add(errorText);

        var result = await ShowValidatedEditorDialogAsync(title, panel, clickArgs =>
        {
            if (string.IsNullOrWhiteSpace(keywordBox.Text))
            {
                errorText.Text = UiText.Get("ValidationKeywordRequired", "Keyword is required.");
                errorText.Visibility = Visibility.Visible;
                clickArgs.Cancel = true;
                return;
            }

            if (!int.TryParse(notificationCooldownBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cooldown) ||
                cooldown < RuleNotificationLimits.MinCooldownSeconds || cooldown > RuleNotificationLimits.MaxCooldownSeconds)
            {
                errorText.Text = UiText.Get(
                    "ValidationNotificationCooldownRange",
                    "Notify cooldown must be between 5 and 86400 seconds (24 hours).");
                errorText.Visibility = Visibility.Visible;
                clickArgs.Cancel = true;
            }
        });
        if (result != ContentDialogResult.Primary)
        {
            return null;
        }

        return new EventRule
        {
            Name = nameBox.Text,
            Keyword = keywordBox.Text,
            Enabled = enabledBox.IsChecked == true,
            CaseSensitive = caseBox.IsChecked == true,
            Mode = GetSelectedLogRuleMode(modeBox),
            MatchDirection = directionBox.SelectedItem is EventMatchDirection direction ? direction : EventMatchDirection.RxOnly,
            HighlightColor = source.HighlightColor,
            BackgroundColor = source.BackgroundColor,
            TrayNotificationEnabled = trayNotificationBox.IsChecked == true,
            SoundNotificationEnabled = soundNotificationBox.IsChecked == true,
            PopupNotificationEnabled = popupNotificationBox.IsChecked == true,
            NotificationCooldownSeconds = int.Parse(notificationCooldownBox.Text, CultureInfo.InvariantCulture)
        };
    }

    private async Task<HighlightRule?> ShowHighlightRuleDialogAsync(string title, HighlightRule source)
    {
        var nameBox = CreateDialogTextBox(source.Name, "e.g. WARN");
        var keywordBox = CreateDialogTextBox(source.Keyword, "ERROR or 49 4E");
        var enabledBox = new CheckBox { Content = "Enabled", IsChecked = source.Enabled };
        var caseBox = new CheckBox { Content = "Case sensitive", IsChecked = source.CaseSensitive };
        var filterBox = new CheckBox { Content = "View filter", IsChecked = source.UseAsViewFilter };
        AppToolTipService.SetToolTip(filterBox, UiText.Get(
            "RuleViewFilterToolTip",
            "Make this rule available in the xterm visible filter selector."));
        AppToolTipService.SetToolTip(caseBox, UiText.Get(
            "RuleCaseToolTip",
            "Case-sensitive Terminal matching. Ignored when Mode is HEX."));
        var foregroundBox = new Grid();
        var backgroundBox = new Grid();
        var foreground = new Views.RuleColorPalette(foregroundBox, _viewModel.HighlightColorPresets, false, source.ForegroundColor);
        var background = new Views.RuleColorPalette(backgroundBox, _viewModel.HighlightColorPresets, true, source.BackgroundColor);
        var priorityBox = CreateDialogTextBox(source.Priority.ToString(CultureInfo.InvariantCulture), "Priority");
        var modeBox = CreateLogRuleModeComboBox(source.Mode);
        AppToolTipService.SetToolTip(modeBox, UiText.Get(
            "RuleModeToolTip",
            "The rule runs only in the selected app mode. Terminal matches decoded text; HEX matches raw bytes."));
        var directionBox = CreateEnumComboBox(source.MatchDirection);
        var errorText = CreateDialogErrorText();
        var panel = CreateDialogPanel();
        panel.Children.Add(CreateDialogField(UiText.Get("DialogName", "Name"), nameBox));
        panel.Children.Add(CreateDialogField("Keyword", keywordBox));
        panel.Children.Add(CreateInlineDialogRow(enabledBox, caseBox, filterBox));
        panel.Children.Add(CreateDialogField("Mode", modeBox));
        panel.Children.Add(CreateDialogField(RuleColors.Field(false), foregroundBox));
        panel.Children.Add(CreateDialogField(RuleColors.Field(true), backgroundBox));
        panel.Children.Add(CreateDialogField("Priority", priorityBox));
        panel.Children.Add(CreateDialogField("Direction", directionBox));
        panel.Children.Add(errorText);

        var result = await ShowValidatedEditorDialogAsync(title, panel, clickArgs =>
        {
            if (string.IsNullOrWhiteSpace(keywordBox.Text))
            {
                errorText.Text = UiText.Get("ValidationKeywordRequired", "Keyword is required.");
                errorText.Visibility = Visibility.Visible;
                clickArgs.Cancel = true;
            }
        });
        if (result != ContentDialogResult.Primary)
        {
            return null;
        }

        var priority = int.TryParse(priorityBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPriority)
            ? parsedPriority
            : source.Priority;

        return new HighlightRule
        {
            Name = nameBox.Text,
            Keyword = keywordBox.Text,
            Enabled = enabledBox.IsChecked == true,
            CaseSensitive = caseBox.IsChecked == true,
            Mode = GetSelectedLogRuleMode(modeBox),
            UseAsViewFilter = filterBox.IsChecked == true,
            ForegroundColor = foreground.Selected,
            BackgroundColor = background.Selected == RuleColors.None ? null : background.Selected,
            Priority = priority,
            MatchDirection = directionBox.SelectedItem is HighlightMatchDirection direction ? direction : HighlightMatchDirection.Both
        };
    }

    private async Task<TxCommand?> ShowSavedCommandDialogAsync(string title, TxCommand source)
    {
        var nameBox = CreateDialogTextBox(source.Name, UiText.Get("QuickNameExample", "e.g. reboot"));
        var groupBox = CreateDialogTextBox(source.Group ?? "", UiText.Get("QuickGroupExample", "e.g. Diagnostics"));
        groupBox.MaxLength = 64;
        var modes = new[] { UiText.Get("QuickEndingGlobal", "Use TX setting (Global)"), "Terminal", "HEX" };
        var modeBox = CreateStringComboBox(modes, modes[source.TxMode switch { TxSendMode.Terminal => 1, TxSendMode.Hex => 2, _ => 0 }]);
        var commandBox = CreateDialogTextBox(source.CommandText,
            (source.TxMode ?? _viewModel.SelectedTxSendMode) == TxSendMode.Hex ? "41 09 42" : "reboot");
        // A single-line TextBox can normalize newlines from a CLI text file.
        // Changing only the label or shortcut must not alter the stored payload.
        var initialText = commandBox.Text;
        string Payload() => commandBox.Text == initialText ? source.CommandText : commandBox.Text;
        commandBox.FontFamily = new FontFamily("Consolas");
        var variables = new CheckBox
        {
            Style = (Style)Application.Current.Resources["CompactCheckBoxStyle"],
            Content = UiText.Get("QuickUseVariables", "Prompt for variables before sending"),
            IsChecked = source.UseVariables
        };
        var example = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        bool IsHex() => modeBox.SelectedIndex == 2 ||
            modeBox.SelectedIndex == 0 && _viewModel.SelectedTxSendMode == TxSendMode.Hex;
        void RefreshVariables()
        {
            var enabled = variables.IsChecked == true;
            example.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            example.Text = IsHex()
                ? UiText.Get("QuickHexVariableExample", "Separate variables from HEX bytes, e.g. AA {ID} FF.")
                : UiText.Get("QuickVariableExample", "Use {RPM}. Repeated names share one value.");
            commandBox.PlaceholderText = IsHex() ? enabled ? "AA {ID} FF" : "41 09 42"
                : enabled ? "set fan {RPM}" : "reboot";
        }

        var endings = new (TxLineEndingMode? Mode, string Label)[]
        {
            (null, UiText.Get("QuickEndingGlobal", "Use TX setting (Global)")),
            (TxLineEndingMode.None, UiText.Get("QuickEndingNone", "No line ending (None)")),
            (TxLineEndingMode.Cr, "CR (0x0D)"),
            (TxLineEndingMode.Lf, "LF (0x0A)"),
            (TxLineEndingMode.Crlf, "CRLF (0x0D 0x0A)")
        };
        var endingBox = CreateStringComboBox(endings.Select(e => e.Label),
            endings.FirstOrDefault(e => e.Mode == source.LineEndingMode).Label);
        var textEnding = endingBox.SelectedIndex;
        void RefreshMode()
        {
            if (endingBox.IsEnabled) textEnding = endingBox.SelectedIndex;
            endingBox.IsEnabled = modeBox.SelectedIndex != 2;
            endingBox.SelectedIndex = endingBox.IsEnabled ? textEnding : 1;
            RefreshVariables();
        }
        RefreshMode();
        AppToolTipService.SetToolTip(endingBox, UiText.Get("LineEndingHelpText",
            "Line endings apply only to Terminal mode. HEX sends exactly the bytes you enter."));

        string? ValidateShortcut(string shortcut)
        {
            var conflict = _viewModel.GetSavedCommandShortcutConflict(shortcut, source);
            return conflict is null ? null : UiText.Format("ShortcutCaptureDuplicate",
                "{0} is already assigned to {1}. Choose another key.", shortcut, conflict.Name);
        }
        var shortcutRecorder = new Views.ShortcutRecorder(source.OptionalShortcut, ValidateShortcut);

        var fields = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        fields.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        void AddField(string label, FrameworkElement input)
        {
            var row = fields.RowDefinitions.Count;
            fields.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var caption = new TextBlock { Text = label, Style = (Style)Root.Resources["FormLabelTextStyle"] };
            input.MinWidth = 0;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(input, caption);
            AddDialogGridChild(fields, caption, row, 0);
            AddDialogGridChild(fields, input, row, 1);
        }
        AddField(UiText.Get("DialogName", "Name"), nameBox);
        AddField(UiText.Get("QuickGroupLabel", "Group (optional)"), groupBox);
        AddField(UiText.Get("SequenceStepTxModeLabel", "TX mode"), modeBox);
        AddField(UiText.Get("DialogCommand", "Command"), commandBox);
        var variableRow = new StackPanel { Spacing = 2, Children = { variables, example } };
        var variableRowIndex = fields.RowDefinitions.Count;
        fields.RowDefinitions.Add(new() { Height = GridLength.Auto });
        AddDialogGridChild(fields, variableRow, variableRowIndex, 1);
        AddField(UiText.Get("DialogLineEnding", "Line ending"), endingBox);
        AddField(UiText.Get("QuickCommandShortcutLabel", "Shortcut (optional)"), shortcutRecorder);

        var errorText = new TextBlock { Style = (Style)Application.Current.Resources["CompactDialogErrorTextStyle"] };
        modeBox.SelectionChanged += (_, _) => { RefreshMode(); errorText.Visibility = Visibility.Collapsed; };
        variables.Click += (_, _) => { RefreshVariables(); errorText.Visibility = Visibility.Collapsed; };
        nameBox.TextChanged += (_, _) => errorText.Visibility = Visibility.Collapsed;
        commandBox.TextChanged += (_, _) => errorText.Visibility = Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(fields);
        panel.Children.Add(shortcutRecorder.ErrorText);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = SharedEditTitle(title, v => v.Commands.SavedCommands.Any(c => c.LibraryId == source.LibraryId)),
            Content = panel,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            PrimaryButtonText = UiText.Get("DialogSave", "Save"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        dialog.Resources["ContentDialogMaxWidth"] = 448d;
        dialog.PrimaryButtonClick += (dialogSender, clickArgs) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                errorText.Text = UiText.Get("ValidationNameRequired", "Name is required.");
                errorText.Visibility = Visibility.Visible;
                nameBox.Focus(FocusState.Programmatic);
                clickArgs.Cancel = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(Payload()))
            {
                errorText.Text = UiText.Get("ValidationCommandRequired", "Command text is required.");
                errorText.Visibility = Visibility.Visible;
                commandBox.Focus(FocusState.Programmatic);
                clickArgs.Cancel = true;
                return;
            }

            if (variables.IsChecked == true && !QuickCommandTemplate.TryParse(Payload(),
                IsHex() ? TxSendMode.Hex : TxSendMode.Terminal, out _, out var templateError))
            {
                errorText.Text = QuickVariableText.Error(templateError);
                errorText.Visibility = Visibility.Visible;
                commandBox.Focus(FocusState.Programmatic);
                clickArgs.Cancel = true;
                return;
            }
            if (variables.IsChecked != true && modeBox.SelectedIndex == 2 && !HexPayloadParser.TryParse(Payload(), out _, out _))
            {
                errorText.Text = UiText.Get("QuickInvalidHex", "Enter complete HEX bytes, e.g. AA 55.");
                errorText.Visibility = Visibility.Visible;
                commandBox.Focus(FocusState.Programmatic);
                clickArgs.Cancel = true;
                return;
            }
            if (!MainViewModel.TryNormalizeSavedCommandShortcut(shortcutRecorder.Shortcut, out var ignoredShortcut, out var shortcutError))
            {
                shortcutRecorder.ShowError(ShortcutReservations.Find(shortcutRecorder.Shortcut) is { } reservation
                    ? reservation.FormatUiError(shortcutRecorder.Shortcut!) : shortcutError);
                clickArgs.Cancel = true;
                return;
            }
            if (ignoredShortcut is not null && ValidateShortcut(ignoredShortcut) is { } conflict)
            {
                shortcutRecorder.ShowError(conflict);
                clickArgs.Cancel = true;
            }
        };

        var result = await ShowWindowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return null;
        }

        MainViewModel.TryNormalizeSavedCommandShortcut(shortcutRecorder.Shortcut, out var normalizedShortcut, out _);
        return new TxCommand(nameBox.Text, Payload())
        {
            UseVariables = variables.IsChecked == true,
            Group = groupBox.Text,
            TxMode = modeBox.SelectedIndex switch { 1 => TxSendMode.Terminal, 2 => TxSendMode.Hex, _ => null },
            LineEndingMode = endingBox.SelectedIndex < 0 ? null : endings[endingBox.SelectedIndex].Mode,
            OptionalShortcut = normalizedShortcut
        };
    }

    private DialogGate? _dialogGate;

    private Task<ContentDialogResult> ShowWindowDialogAsync(ContentDialog dialog)
    {
        if (_backgroundTab || IsClosingOrClosed) return Task.FromResult(ContentDialogResult.None);
        _dialogGate ??= new DialogGate(ex =>
        {
            RuntimeDiagnostics.RecordError("MainWindow.ShowWindowDialogAsync", ex);
            _viewModel.ReportDialogError(ex.Message);
        });
        return _dialogGate.ShowAsync(() => dialog.ShowAsync().AsTask());
    }

    private async Task<CommandSequence?> ShowCommandSequenceDialogAsync(string title, CommandSequence source)
    {
        var nameBox = CreateDialogTextBox(source.Name, UiText.Get("SequenceNameExample", "e.g. Boot Check"));
        var errorText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.WrapWholeWords,
            Visibility = Visibility.Collapsed
        };

        var panel = CreateDialogPanel();
        panel.Children.Add(CompactForm.Row(UiText.Get("DialogName", "Name"), nameBox, shortLabel: true));
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = SharedEditTitle(title, v => v.CommandSequences.Any(c => c.Name == source.Name)),
            Content = panel,
            PrimaryButtonText = UiText.Get("DialogSave", "Save"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (_, clickArgs) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                errorText.Text = UiText.Get("ValidationNameRequired", "Name is required.");
                errorText.Visibility = Visibility.Visible;
                clickArgs.Cancel = true;
            }

        };

        var result = await ShowWindowDialogAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return null;
        }

        var sequence = CloneCommandSequence(source);
        sequence.Name = nameBox.Text;
        return sequence;
    }

    private async Task<CommandSequenceStep?> ShowCommandSequenceStepDialogAsync(string title, CommandSequenceStep source)
    {
        var dialog = new SerialMonitor.WinUI.Views.SequenceStepDialog(source,
            _viewModel.GetSequenceStepInputMode(_viewModel.SelectedCommandSequenceStep), _viewModel.SelectedTxSendMode) { XamlRoot = Root.XamlRoot };
        dialog.Title = SharedEditTitle(dialog.Title?.ToString() ?? "시퀀스 단계",
            v => v.CommandSequences.Any(c => c.Name == _viewModel.SelectedCommandSequenceName));
        return await ShowWindowDialogAsync(dialog) == ContentDialogResult.Primary ? dialog.Result : null;
    }

    private async Task<ContentDialogResult> ShowEditorDialogAsync(string title, object content)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = UiText.Get("DialogSave", "Save"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        return await ShowWindowDialogAsync(dialog);
    }

    private async Task<ContentDialogResult> ShowValidatedEditorDialogAsync(
        string title,
        object content,
        Action<ContentDialogButtonClickEventArgs> validatePrimaryClick)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = UiText.Get("DialogSave", "Save"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (_, clickArgs) => validatePrimaryClick(clickArgs);

        return await ShowWindowDialogAsync(dialog);
    }

    private async Task<bool> ConfirmDeleteAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = SharedEditTitle(title, _ => true),
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.WrapWholeWords
            },
            PrimaryButtonText = UiText.Get("DialogDelete", "Delete"),
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        return await ShowWindowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private static StackPanel CreateDialogPanel()
    {
        return new StackPanel
        {
            Spacing = 4,
            MinWidth = 320
        };
    }

    private static TextBox CreateDialogTextBox(string text, string placeholder)
    {
        return new TextBox
        {
            Style = (Style)Application.Current.Resources["CompactFormTextBoxStyle"],
            Text = text,
            PlaceholderText = placeholder
        };
    }

    private static ComboBox CreateEnumComboBox<T>(T selected)
        where T : struct, Enum
    {
        return new ComboBox
        {
            ItemsSource = Enum.GetValues<T>(),
            SelectedItem = selected,
            Style = (Style)Application.Current.Resources["CompactFormComboBoxStyle"]
        };
    }

    private static ComboBox CreateLogRuleModeComboBox(LogRuleMatchMode selected)
    {
        var textItem = new ComboBoxItem
        {
            Content = "Terminal",
            Tag = LogRuleMatchMode.Terminal
        };
        var hexItem = new ComboBoxItem
        {
            Content = "HEX",
            Tag = LogRuleMatchMode.Hex
        };
        var comboBox = new ComboBox
        {
            Style = (Style)Application.Current.Resources["CompactFormComboBoxStyle"]
        };
        comboBox.Items.Add(textItem);
        comboBox.Items.Add(hexItem);
        comboBox.SelectedItem = selected == LogRuleMatchMode.Hex
            ? hexItem
            : textItem;
        return comboBox;
    }

    private static LogRuleMatchMode GetSelectedLogRuleMode(ComboBox comboBox)
    {
        return comboBox.SelectedItem is ComboBoxItem { Tag: LogRuleMatchMode mode }
            ? mode
            : LogRuleMatchMode.Terminal;
    }

    private static ComboBox CreateStringComboBox(IEnumerable<string> items, string? selected)
    {
        var values = items.ToArray();
        return new ComboBox
        {
            Style = (Style)Application.Current.Resources["CompactFormComboBoxStyle"],
            ItemsSource = values,
            SelectedItem = values.FirstOrDefault(value => string.Equals(value, selected, StringComparison.OrdinalIgnoreCase)) ?? values.FirstOrDefault()
        };
    }

    private static Grid CreateDialogField(string label, FrameworkElement input) => CompactForm.Row(label, input);

    private static FrameworkElement CreateDialogHint(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 11,
            Opacity = 0.82,
            TextWrapping = TextWrapping.WrapWholeWords
        };
    }

    private static TextBlock CreateDialogErrorText()
    {
        return new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.WrapWholeWords,
            Visibility = Visibility.Collapsed
        };
    }

    private static FrameworkElement CreateInlineDialogRow(params UIElement[] children)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4
        };
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return panel;
    }

    private static void AddDialogGridChild(
        Grid grid,
        FrameworkElement child,
        int row,
        int column,
        int columnSpan = 1)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        Grid.SetColumnSpan(child, columnSpan);
        grid.Children.Add(child);
    }

    private static bool IsTextInputSource(object? source)
    {
        return HasAncestor<TextBox>(source) ||
            HasAncestor<PasswordBox>(source) ||
            HasAncestor<RichEditBox>(source);
    }

    private bool IsSearchBoxSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (ReferenceEquals(current, SearchTextBox))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current) ??
                (current as FrameworkElement)?.Parent as DependencyObject;
        }

        return false;
    }

    private static bool IsWebViewSource(object? source)
    {
        return HasAncestor<WebView2>(source);
    }

    private static bool HasAncestor<T>(object? source)
        where T : DependencyObject
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is T)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current) ??
                (current as FrameworkElement)?.Parent as DependencyObject;
        }

        return false;
    }

    private static T? FindVisualDescendant<T>(DependencyObject parent, string name)
        where T : FrameworkElement
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < childCount; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T matchingChild && matchingChild.Name == name)
            {
                return matchingChild;
            }

            var descendant = FindVisualDescendant<T>(child, name);
            if (descendant is not null)
            {
                return descendant;
            }
        }

        return null;
    }

    private static EventRule CloneEventRule(EventRule rule)
    {
        return new EventRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            MatchDirection = rule.MatchDirection,
            HighlightColor = rule.HighlightColor,
            BackgroundColor = rule.BackgroundColor,
            TrayNotificationEnabled = rule.TrayNotificationEnabled,
            SoundNotificationEnabled = rule.SoundNotificationEnabled,
            PopupNotificationEnabled = rule.PopupNotificationEnabled,
            NotificationCooldownSeconds = rule.NotificationCooldownSeconds,
            TriggerSequenceName = rule.TriggerSequenceName
        };
    }

    private static LogRule CloneLogRule(LogRule rule)
    {
        return rule.Clone();
    }

    private static HighlightRule CloneHighlightRule(HighlightRule rule)
    {
        return new HighlightRule
        {
            Name = rule.Name,
            Keyword = rule.Keyword,
            Enabled = rule.Enabled,
            CaseSensitive = rule.CaseSensitive,
            UseRegex = rule.UseRegex,
            Mode = rule.Mode,
            UseAsViewFilter = rule.UseAsViewFilter,
            ForegroundColor = rule.ForegroundColor,
            BackgroundColor = rule.BackgroundColor,
            Priority = rule.Priority,
            MatchDirection = rule.MatchDirection
        };
    }

    private static CommandSequence CloneCommandSequence(CommandSequence sequence)
    {
        return new CommandSequence
        {
            Name = sequence.Name,
            RepeatCount = sequence.RepeatCount,
            Steps = new System.Collections.ObjectModel.ObservableCollection<CommandSequenceStep>(
                sequence.Steps.Select(CloneCommandSequenceStep))
        };
    }

    private static CommandSequenceStep CloneCommandSequenceStep(CommandSequenceStep step)
    {
        return new CommandSequenceStep
        {
            Name = step.Name,
            Kind = step.Kind,
            CommandText = step.CommandText,
            LineEndingMode = step.LineEndingMode,
            DelayAfterMs = step.DelayAfterMs,
            DelayAfterMatchMs = step.DelayAfterMatchMs,
            Comment = step.Comment,
            IsEnabled = step.IsEnabled,
            TxMode = step.TxMode,
            CaptureMs = step.CaptureMs,
            Expect = step.Expect is null ? null : step.Expect with { },
            ResponseCheck = step.ResponseCheck is null ? null : step.ResponseCheck with { }
        };
    }

    private void CommandTextBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsClosingOrClosed || _backgroundTab) { args.Handled = true; return; }
        if (AppShortcuts.Matches(AppShortcutAction.HistoryPrevious, args.Key))
        {
            args.Handled = _viewModel.NavigateCommandHistory(direction: -1);
            if (args.Handled)
            {
                CommandTextBox.SelectionStart = CommandTextBox.Text.Length;
            }

            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.HistoryNext, args.Key))
        {
            args.Handled = _viewModel.NavigateCommandHistory(direction: 1);
            if (args.Handled)
            {
                CommandTextBox.SelectionStart = CommandTextBox.Text.Length;
            }

            return;
        }

        if (AppShortcuts.Matches(AppShortcutAction.CommandSubmit, args.Key) && _viewModel.SendCommand.CanExecute(null))
        {
            args.Handled = true;
            _viewModel.SendCommand.Execute(null);
        }
    }
}

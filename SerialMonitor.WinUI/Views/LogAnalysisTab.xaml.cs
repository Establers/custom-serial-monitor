using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.Services.LogAnalysis;
using SerialMonitor.WinUI.ViewModels;
using static SerialMonitor.WinUI.ReviewText;

namespace SerialMonitor.WinUI;

public sealed partial class LogAnalysisTab : UserControl, IConnectionTab
{
    private readonly SerialTabWindow _host;
    private readonly DialogGate _dialogs;
    private readonly WeakReference<MainViewModel> _origin;
    private readonly string[] _colors;
    private readonly Microsoft.UI.Xaml.Media.FontFamily _font;
    private readonly int _fontSize;
    private readonly Dictionary<int, string>? _devices;
    private IReadOnlyDictionary<string, ModbusDevicePreset>? _definitions;
    private SavedLogSource[] _files;
    private List<LogRule> _rules;
    private SavedLogAnalysis? _run;
    private MatchedRows? _search;
    private MatchedRows? _selection;
    private CancellationTokenSource? _work;
    private Task _canceling = Task.CompletedTask;
    private AnalysisWorkQueue.Lease? _lease;
    private readonly List<IDisposable> _retired = new();
    private bool _publishing;
    private LogInterpretation _requestedMode = new(false, false);
    private ProtocolKind? _requestedProtocol;
    private Task _operation = Task.CompletedTask;
    private SavedLogAnalysis? _preview;
    private Task _previewRead = Task.CompletedTask;
    private bool _closed, _binding, _dirty;
    private readonly object _progressGate = new();
    private ScanProgress _progress;

    public FrameworkElement Page => this;
    public string TabLabel { get; }
    public bool HasDialog => _dialogs.IsActive;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public IReadOnlyList<string> ActiveJobs() => Array.Empty<string>();
    public void SetTabState(bool visible, bool active)
    {
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateActivityRing();
    }

    private void ShowActivity(bool busy)
    {
        Stop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateActivityRing();
    }

    private void UpdateActivityRing()
    {
        if (!_closed && Visibility == Visibility.Visible && Stop.Visibility == Visibility.Visible)
            ActivityRing.Begin();
        else ActivityRing.Stop();
    }

    public void ReportError(string message)
    {
        Notice.Text = message;
        AppToolTipService.SetToolTip(Notice, message);
    }

    internal LogAnalysisTab(SerialTabWindow host, MainViewModel origin, SavedLogSource[] files)
    {
        _host = host;
        _files = files;
        _origin = new(origin);
        _rules = origin.LogRules.Select(r => r.Clone()).ToList();
        _colors = origin.HighlightColorPresets.ToArray();
        _font = new(origin.SelectedXtermFontOption.Family == XtermFontFamily.JetBrainsMono ?
            "JetBrains Mono, Consolas" : origin.SelectedXtermFontOption.DisplayName);
        _fontSize = origin.XtermFontSize;
        _devices = origin.Protocol.GetMonitorProducts();
        _dialogs = new(ex => ReportError(ex.Message));
        TabLabel = $"[{Get("Tab")}] {files[0].Name}";
        InitializeComponent();
        _raw = new(RawRows, RawScroll, _fontSize + 3, ShowRange, ReportError, ScrollBusyChanged, PrepareRow);
        _results = new(Results, ResultScroll, 24, ShowResultRange, ReportError, ScrollBusyChanged);
        Protocol.ItemsSource = Protocols;
        ReadOnlyLabel.Text = Get("ReadMode");
        Heading.Text = files[0].Name + (files.Length == 1 ? "" : $"  +{files.Length - 1}");
        AppToolTipService.SetToolTip(Heading, string.Join("\n", files.Take(32).Select(f => f.Path)));
        AppToolTipService.SetToolTip(Target, Get("GoHint"));
        AppToolTipService.SetToolTip(Case, UiText.Get("RuleCaseToolTip", "Case sensitive"));
        AppToolTipService.SetToolTip(PanelHint, Get("ChangeHint"));
        AppToolTipService.SetToolTip(Stop, Get("CancelHint"));
        foreach (var (button, key) in new (Button, string)[]
        {
            (Find, "Find"), (Navigate, "Navigate"), (Setup, "FileActions"), (DetailButton, "ShowDetail"),
            (CloseGo, "Close"), (First, "FirstRecord"), (Last, "LastRecord"), (Refresh, "Reload"), (Export, "Save")
        })
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, Get(key));
            AppToolTipService.SetToolTip(button, Get(key));
        }
        ActualThemeChanged += (_, _) => { if (!_closed) _raw.Repaint(); };
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) => _closed || _work?.IsCancellationRequested == true
        ? Task.FromResult(ContentDialogResult.None) : _dialogs.ShowAsync(() =>
    {
        dialog.XamlRoot = XamlRoot;
        dialog.RequestedTheme = ActualTheme;
        return dialog.ShowAsync().AsTask();
    });

    public async Task ShutdownTabAsync()
    {
        _closed = true;
        ActivityRing.Stop();
        TryCancelWork();
        var pending = Task.WhenAll(_operation, _raw.Close(), _results.Close());
        await AnalysisWorkQueue.CloseAsync(pending, () =>
        {
            _search?.Dispose();
            _run?.Dispose();
        }, () => Volatile.Read(ref _lease), ex => RuntimeDiagnostics.RecordError("Analysis.Close", ex),
            TimeSpan.FromMilliseconds(750));
    }

    internal bool TryCancelWork()
    {
        if (_work == null && (_raw.Slow || _results.Slow))
        {
            _raw.CancelScroll();
            _results.CancelScroll();
            Notice.Text = Get("Canceled");
            return true;
        }
        if (_work is not { IsCancellationRequested: false } work || _publishing && !_closed) return false;
        _results.CancelDeferredSelection();
        _canceling = work.CancelAsync();
        if (!_closed)
        {
            Stop.IsEnabled = false;
            Notice.Text = Get("Canceling");
        }
        return true;
    }

    private void Publish(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _publishing = true;
        ShowActivity(false);
    }

    private void Retire(IDisposable? index)
    {
        if (index != null) _retired.Add(index);
    }

    public Task ShowTabSettingsAsync() => Execute(ConfigureAsync);

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        Heading.MaxWidth = Math.Clamp(width - 514, 0, 440);
        FormatLabel.Visibility = width < 530 ? Visibility.Collapsed : Visibility.Visible;
        ReadOnlyLabel.Visibility = width < 398 ? Visibility.Collapsed : Visibility.Visible;
        ActionScroll.MaxWidth = Math.Max(100, width - 18);
        NavigationTools.MaxWidth = Math.Max(60, width - 237);
        Notice.MaxWidth = width * .52;
        ArrangePacketPane();
    }

    private void ArrangePacketPane()
    {
        bool side = Workspace.ActualWidth >= 900;
        Grid.SetColumn(PacketPane, side ? 2 : 0);
        Grid.SetColumnSpan(PacketPane, side ? 1 : 2);
        Grid.SetRow(PacketPane, side ? 0 : 1);
        PacketPane.Width = side ? Workspace.ActualWidth * .38 : double.NaN;
        PacketPane.MaxHeight = side ? double.PositiveInfinity : Math.Max(48, Workspace.ActualHeight * .08);
        PacketPane.BorderThickness = side ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
    }

    internal void Start(LogInterpretation mode, ProtocolKind? protocol)
    {
        // Stop is available even while waiting for another tab. Reload must
        // retain the confirmed interpretation before the first worker starts.
        if (_closed || _work != null) return;
        if (_run?.Complete != true)
        {
            _requestedMode = mode;
            _requestedProtocol = protocol;
        }
        _ = Execute(token => BuildAsync(_files, mode, protocol, token), true);
    }

    private Task Execute(Func<CancellationToken, Task> action, bool scan = false, bool resultNavigation = false)
    {
        if (_closed || _work != null || HasDialog) return Task.CompletedTask;
        _work = new();
        return _operation = RunAsync(action, scan, _work, resultNavigation);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, bool scan, CancellationTokenSource work,
        bool resultNavigation)
    {
        var timer = DispatcherQueue.CreateTimer();
        try
        {
            Notice.Text = "";
            _publishing = false;
            _canceling = Task.CompletedTask;
            Stop.IsEnabled = true;
            SetScanControls(false, resultNavigation);
            timer.Interval = TimeSpan.FromMilliseconds(scan ? 150 : 300);
            timer.Tick += (_, _) =>
            {
                if (_closed || _work != work || _publishing || HasDialog || work.IsCancellationRequested) return;
                if (scan)
                {
                    if (_lease != null) ShowProgress();
                }
                else
                {
                    ShowActivity(true);
                    Summary.Text = Get("Reading");
                }
            };
            timer.Start();
            if (scan)
            {
                SetProgress(default);
                ShowActivity(true);
                Summary.Text = Get("Waiting");
                _lease = await _host.AnalysisSlot.EnterAsync(work.Token);
                work.Token.ThrowIfCancellationRequested();
                ShowProgress();
            }
            // No index can be retired while a previous viewport still reads it.
            await Task.WhenAll(_raw.Suspend(), _results.Suspend(resultNavigation));
            work.Token.ThrowIfCancellationRequested();
            await action(work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { if (!_closed) Notice.Text = Get("Canceled"); }
        catch (Exception ex)
        {
            if (!_closed) ReportError(ex is AnalysisSpaceException ? Get("Space") :
                ex is InvalidDataException ? Get("Unsupported") + " " + ex.Message : ex.Message);
        }
        finally
        {
            timer.Stop();
            try { await _canceling; }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.Cancel", ex); }
            try
            {
                if (_retired.Count > 0)
                {
                    await Task.Run(() =>
                    {
                        foreach (var item in _retired)
                        {
                            try { item.Dispose(); }
                            catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.Retire", ex); }
                        }
                    });
                    _retired.Clear();
                }
            }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.Retire", ex); }
            Interlocked.Exchange(ref _lease, null)?.Dispose();
            work.Dispose();
            _work = null;
            if (!_closed)
            {
                ShowActivity(false);
                SetScanControls(true);
                _raw.Resume();
                _results.Resume();
                UpdateSummary();
            }
        }
    }

    private void SetScanControls(bool enabled, bool resultNavigation = false)
    {
        // Conflicting selection changes must not be accepted and silently
        // dropped while a slow page or packet read is running.
        ToolTabs.IsEnabled = Filter.IsEnabled = enabled;
        // Disabling the focused list sends subsequent arrow keys elsewhere.
        // During a linked source lookup, defer navigation in its viewport.
        Results.IsEnabled = enabled || resultNavigation;
        Results.IsHitTestVisible = enabled;
        foreach (var control in new Control[] { Setup, Refresh, RunSearch, Marker, All, ReturnToResults,
            PreviousTx, PacketAt, FirstIssue, Export, Find, DetailButton, AnalyzePackets,
            Protocol, OnlyErrors, Recheck, LoadRules, AddRule, EditRule, DeleteRule, Requests })
            control.IsEnabled = enabled;
        if (enabled)
        {
            All.IsEnabled = _selection != null;
            PreviousTx.IsEnabled = _run?.Complete == true;
            Requests.IsEnabled = Result is ModbusRtuFrame && PacketPane.Visibility == Visibility.Visible;
            UpdateSelectionActions();
        }
    }

    private void SetProgress(ScanProgress value) { lock (_progressGate) _progress = value; }
    private void UpdateRows(long rows) => SetProgress(new(rows, _run!.Source.Rows, rows, 0, 0));

    private void ShowProgress()
    {
        if (_closed) return;
        ScanProgress p;
        lock (_progressGate) p = _progress;
        var percent = Math.Min(99, 100d * p.Bytes / Math.Max(1, p.Total));
        Summary.Text = $"{Get("Progress")} {percent:N0}%    ·    {p.Rows:N0}    ·    Events {p.Events:N0}    ·    Protocol {p.Packets:N0}";
        if (_preview != null) _raw.Extend(p.Rows);
    }

    private void UpdateSummary()
    {
        if (_run is not { } run) { Summary.Text = Get("Partial"); return; }
        var m = run.Source.Mode;
        var formats = "RX " + (m.RxHex ? "HEX" : "Terminal") + " / TX " + (m.TxHex ? "HEX" : "Terminal");
        FormatLabel.Text = m.RxHex == m.TxHex ? (m.RxHex ? "HEX" : "Terminal") : formats;
        Summary.Text = $"{Get(run.Complete ? "Done" : "Partial")}  |  {Get("Rows")} {run.Source.Rows:N0}  |  Events {run.Rules.Events:N0}" +
            (run.Packets == null ? "" : $"  |  Protocol {run.Packets.Count:N0}  |  CRC × {run.Packets.CrcErrors:N0}") +
            (run.Excluded == 0 ? "" : $"  |  {Get("Excluded")} {run.Excluded:N0}") +
            $"  |  {Get("Clock")}";
        AppToolTipService.SetToolTip(Summary, $"{Summary.Text}\n{Get("IndexSize")} {(run.IndexSize + (_search?.Size ?? 0)) / 1024d:N1} KiB");
        FirstIssue.Visibility = run.FirstExcluded > 0 ? Visibility.Visible : Visibility.Collapsed;
        Export.IsEnabled = run.Source.Rows > 0;
        PacketAt.IsEnabled = run.Packets?.Count > 0;
        Recheck.IsEnabled = run.Complete;
        AnalyzePackets.IsEnabled = run.Complete && (m.RxHex || m.TxHex);
    }

    private async Task ConfigureAsync(CancellationToken token)
    {
        var setup = new LogAnalysisSetup(_files, ProtocolIndex, _rules.Count, _run?.Source.Mode ?? _requestedMode);
        if (await ShowDialogAsync(setup.Dialog) != ContentDialogResult.Primary || _closed) return;
        // Defer until the dialog operation has released its slot.
        DispatcherQueue.TryEnqueue(() => Start(setup.Mode, setup.Protocol));
    }

    private ProtocolKind? CurrentProtocol => _run?.Complete == true ? _run.Packets?.Kind : _requestedProtocol;

    private int ProtocolIndex => CurrentProtocol switch
    {
        ProtocolKind.ModbusRtu => 1, ProtocolKind.BacnetMstp => 2, _ => 0
    };

    private async Task BuildAsync(SavedLogSource[] sources, LogInterpretation mode, ProtocolKind? protocol, CancellationToken token)
    {
        var run = new SavedLogAnalysis(new(sources, mode));
        var rules = _rules.Select(r => r.Clone()).ToArray();
        DisplayRow[] page;
        PacketSnapshot[]? packets = null;
        long row, offset;
        bool firstPass = _run == null;
        bool preview = firstPass;
        if (preview) _preview = run;
        try
        {
            try
            {
                await Task.Run(() => run.Build(rules, protocol, progress =>
                {
                    SetProgress(progress);
                    if (!preview) return;
                    preview = false;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_closed && _preview == run && _previewRead.IsCompleted && !token.IsCancellationRequested)
                            _previewRead = PreviewAsync(run, 1, token);
                    });
                }, token), token);
            }
            finally
            {
                _preview = null;
                await _previewRead;
                await _raw.Suspend();
            }
            token.ThrowIfCancellationRequested();
            row = Math.Clamp(Row, 1, Math.Max(1, run.Source.Rows));
            offset = _raw.Bounds(run.Source.Rows).Clamp(_raw.Top);
            bool showPackets = ReferenceEquals(ToolTabs.SelectedItem, PacketMode);
            page = await LoadRowsAsync(run, null, offset, token);
            if (showPackets)
                packets = await LoadPacketsAsync(run, run.Packets, 0, false, token);
            Publish(token);
        }
        catch (Exception ex) when (!_closed && _run == null && run.Source.Rows > 0 &&
            (ex is OperationCanceledException && token.IsCancellationRequested || ex is IOException && !run.Complete))
        {
            // A stopped first pass keeps its committed prefix only. Never
            // read another page (possibly a slow remote file) after Stop.
            if (run.Complete) await Task.Run(run.DiscardResults);
            if (_closed) { Retire(run); throw; }
            _run = run;
            _files = sources;
            Protocol.SelectedIndex = protocol switch { ProtocolKind.ModbusRtu => 1, ProtocolKind.BacnetMstp => 2, _ => 0 };
            RefreshFilters();
            if (_raw.Active) _raw.Freeze(run.Source.Rows);
            else
            {
                RangeText.Text = $"0 / {run.Source.Rows:N0}";
                First.IsEnabled = Last.IsEnabled = true;
            }
            Results.ItemsSource = null;
            EmptyState.Text = Get("PartialHint");
            throw;
        }
        catch
        {
            Retire(run);
            if (_run == null && !_closed)
            {
                _raw.Unbind();
                Location.Text = RangeText.Text = "";
            }
            throw;
        }

        // No await or file access between retiring the old state and
        // installing the prepared source, rows and inspector selection.
        ResetSelection();
        Retire(_run);
        _run = run;
        _files = sources;
        _dirty = false;
        _packetOffset = 0;
        Protocol.SelectedIndex = ProtocolIndex;
        OnlyErrors.IsChecked = false;
        RefreshFilters();
        DisplayRows(page, offset, run.Source.Rows, row,
            savedRank: firstPass ? _raw.SelectedRank : -1, savedItem: firstPass ? SelectedRecord : null);
        await ShowPanelAsync(token, packetPage: packets);
    }

    private void ResetSelection()
    {
        _returnTo = null;
        ReturnToResults.Visibility = Visibility.Collapsed;
        _selection = null;
        Retire(_search);
        _search = null;
        _binding = true;
        Filter.SelectedIndex = 0;
        _binding = false;
    }

    private void Input_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        bool search = ReferenceEquals(sender, Query);
        if (!AppShortcuts.Matches(search ? AppShortcutAction.SearchSubmitNext : AppShortcutAction.EditorConfirm, args.Key)) return;
        args.Handled = true;
        Dispatch(search ? RunSearch : Go);
    }

    private void Action_Click(object sender, RoutedEventArgs args) => Dispatch((Control)sender);

    private void Dispatch(Control sender)
    {
        if (sender == Stop) { TryCancelWork(); return; }
        if (sender == Navigate || sender == CloseGo)
        {
            GoBar.Visibility = sender == Navigate && GoBar.Visibility == Visibility.Collapsed
                ? Visibility.Visible : Visibility.Collapsed;
            if (GoBar.Visibility == Visibility.Visible) { Target.Focus(FocusState.Programmatic); Target.SelectAll(); }
            return;
        }
        if (_work != null)
        {
            if (_preview is { } preview && _previewRead.IsCompleted && preview.Source.Rows > 0 &&
                (sender == First || sender == Last || sender == Go))
            {
                long row = sender == First ? 1 : preview.Source.Rows;
                if (sender == Go && (!long.TryParse(Target.Text, out row) || row < 1 || row > preview.Source.Rows))
                { Notice.Text = Get("PreviewLimit"); return; }
                _previewRead = PreviewAsync(preview, row, _work.Token);
            }
            return;
        }
        if (sender == Setup) { _ = ShowTabSettingsAsync(); return; }
        if (sender == Find)
        {
            ToolTabs.SelectedItem = SearchMode;
            Query.Focus(FocusState.Programmatic);
            Query.SelectAll();
            return;
        }
        if (sender == Refresh)
        {
            _ = Execute(async token =>
            {
                var paths = _files.Select(f => f.Path).ToArray();
                var files = await Task.Run(() => SavedLogSource.Inspect(paths, token), token);
                token.ThrowIfCancellationRequested();
                await BuildAsync(files, _run?.Source.Mode ?? _requestedMode, CurrentProtocol, token);
            }, true);
            return;
        }
        if (_run is null) return;
        bool scan = sender == RunSearch || sender == Recheck || sender == AnalyzePackets || sender == Export || sender == Marker || sender == Go;
        _ = Execute(token => HandleAsync(sender, token), scan);
    }
}

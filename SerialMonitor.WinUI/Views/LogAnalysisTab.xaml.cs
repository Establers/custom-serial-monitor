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
    private Task _operation = Task.CompletedTask;
    private SavedLogAnalysis? _preview;
    private Task _previewRead = Task.CompletedTask;
    private bool _closed, _binding, _dirty;
    private readonly object _progressGate = new();
    private ScanProgress _progress;
    private const int PageSize = 128;

    public FrameworkElement Page => this;
    public string TabLabel { get; }
    public bool HasDialog => _dialogs.IsActive;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public IReadOnlyList<string> ActiveJobs() => Array.Empty<string>();
    public void SetTabState(bool visible, bool active) => Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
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
        Protocol.ItemsSource = Protocols;
        ReadOnlyLabel.Text = Get("ReadMode");
        Heading.Text = files[0].Name + (files.Length == 1 ? "" : $"  +{files.Length - 1}");
        AppToolTipService.SetToolTip(Heading, string.Join("\n", files.Take(32).Select(f => f.Path)));
        AppToolTipService.SetToolTip(Target, Get("GoHint"));
        AppToolTipService.SetToolTip(Case, UiText.Get("RuleCaseToolTip", "Case sensitive"));
        AppToolTipService.SetToolTip(PanelHint, Get("ChangeHint"));
        AppToolTipService.SetToolTip(First, Get("FirstPage"));
        AppToolTipService.SetToolTip(Prev, Get("PrevPage"));
        AppToolTipService.SetToolTip(Next, Get("NextPage"));
        AppToolTipService.SetToolTip(Last, Get("LastPage"));
        foreach (var (button, key) in new (Button, string)[]
        {
            (Find, "Find"), (Navigate, "Navigate"), (Setup, "FileActions"), (DetailButton, "ShowDetail"),
            (CloseGo, "Close"), (SearchPrev, "PrevPage"), (SearchNext, "NextPage"),
            (PacketPrev, "PrevPage"), (PacketNext, "NextPage"), (Refresh, "Reload"), (Export, "Save")
        })
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, Get(key));
            AppToolTipService.SetToolTip(button, Get(key));
        }
        ActualThemeChanged += (_, _) =>
        {
            if (_run != null && _work == null && !_closed)
                _ = Execute(token => ShowPageAsync(_offset, Row, token));
        };
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) => _dialogs.ShowAsync(() =>
    {
        dialog.XamlRoot = XamlRoot;
        dialog.RequestedTheme = ActualTheme;
        return dialog.ShowAsync().AsTask();
    });

    public async Task ShutdownTabAsync()
    {
        _closed = true;
        _work?.Cancel();
        await _operation;
        _search?.Dispose();
        _run?.Dispose();
        _run = null;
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
        Grid.SetColumn(PacketPane, side ? 1 : 0);
        Grid.SetRow(PacketPane, side ? 0 : 1);
        PacketPane.Width = side ? Workspace.ActualWidth * .38 : double.NaN;
        PacketPane.MaxHeight = side ? double.PositiveInfinity : Math.Max(48, Workspace.ActualHeight * .08);
        PacketPane.BorderThickness = side ? new Thickness(1, 0, 0, 0) : new Thickness(0, 1, 0, 0);
    }

    internal void Start(LogInterpretation mode, ProtocolKind? protocol) =>
        _ = Execute(token => BuildAsync(_files, mode, protocol, token), true);

    private Task Execute(Func<CancellationToken, Task> action, bool scan = false)
    {
        if (_closed || _work != null || HasDialog) return Task.CompletedTask;
        _work = new();
        return _operation = RunAsync(action, scan, _work);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, bool scan, CancellationTokenSource work)
    {
        bool acquired = false;
        var timer = DispatcherQueue.CreateTimer();
        try
        {
            Notice.Text = "";
            if (scan)
            {
                SetScanControls(false);
                SetProgress(default);
                Stop.Visibility = Progress.Visibility = Visibility.Visible;
                Progress.IsIndeterminate = true;
                Summary.Text = Get("Waiting");
                await _host.AnalysisSlot.WaitAsync(work.Token);
                acquired = true;
                timer.Interval = TimeSpan.FromMilliseconds(150);
                timer.Tick += (_, _) => ShowProgress();
                timer.Start();
                ShowProgress();
            }
            await action(work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { if (!_closed) Notice.Text = Get("Canceled"); }
        catch (Exception ex) { if (!_closed) ReportError(ex is InvalidDataException ? Get("Unsupported") + " " + ex.Message : ex.Message); }
        finally
        {
            timer.Stop();
            if (acquired) _host.AnalysisSlot.Release();
            work.Dispose();
            _work = null;
            if (!_closed)
            {
                Stop.Visibility = Progress.Visibility = Visibility.Collapsed;
                if (scan) SetScanControls(true);
                UpdateSummary();
            }
        }
    }

    private void SetScanControls(bool enabled)
    {
        foreach (var control in new Control[] { Setup, Refresh, RunSearch, Filter, Marker, All, ReturnToResults,
            PreviousTx, PacketAt, FirstIssue, Export, ToolTabs, Find, DetailButton, Results, AnalyzePackets,
            Protocol, OnlyErrors, Recheck, LoadRules, AddRule, EditRule, DeleteRule, Requests })
            control.IsEnabled = enabled;
        if (enabled)
        {
            All.IsEnabled = _selection != null;
            Requests.IsEnabled = Result is ModbusRtuFrame;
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
        Progress.IsIndeterminate = p.Total == 0;
        Progress.Value = Math.Min(99, 100d * p.Bytes / Math.Max(1, p.Total));
        Summary.Text = $"{Get("Progress")} {Progress.Value:N0}%    ·    {p.Rows:N0}    ·    Events {p.Events:N0}    ·    Protocol {p.Packets:N0}";
        if (_preview != null && p.Rows > _offset + PageSize) Last.IsEnabled = Next.IsEnabled = true;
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
        AppToolTipService.SetToolTip(Summary, $"{Summary.Text}\n{Get("IndexSize")} {run.IndexSize / 1024d:N1} KiB");
        FirstIssue.Visibility = run.FirstExcluded > 0 ? Visibility.Visible : Visibility.Collapsed;
        Export.IsEnabled = run.Source.Rows > 0;
        PacketAt.IsEnabled = run.Packets?.Count > 0;
        Recheck.IsEnabled = run.Complete;
        AnalyzePackets.IsEnabled = run.Complete && (m.RxHex || m.TxHex);
    }

    private async Task ConfigureAsync(CancellationToken token)
    {
        var setup = new LogAnalysisSetup(_files, ProtocolIndex, _rules.Count, _run?.Source.Mode);
        if (await ShowDialogAsync(setup.Dialog) != ContentDialogResult.Primary || _closed) return;
        // Defer until the dialog operation has released its slot.
        DispatcherQueue.TryEnqueue(() => Start(setup.Mode, setup.Protocol));
    }

    private int ProtocolIndex => _run?.Packets?.Kind switch
    {
        ProtocolKind.ModbusRtu => 1, ProtocolKind.BacnetMstp => 2, _ => 0
    };

    private async Task BuildAsync(SavedLogSource[] sources, LogInterpretation mode, ProtocolKind? protocol, CancellationToken token)
    {
        var run = new SavedLogAnalysis(new(sources, mode));
        var rules = _rules.ToArray();
        bool preview = _run == null;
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
                        if (!_closed && _preview == run && !token.IsCancellationRequested)
                            _previewRead = PreviewPageAsync(run, First, token);
                    });
                }, token), token);
            }
            finally
            {
                _preview = null;
                await _previewRead;
            }
        }
        catch
        {
            if (_closed || _run != null || run.Source.Rows == 0) { run.Dispose(); throw; }
            await AdoptAsync(run, sources, CancellationToken.None);
            throw;
        }
        await AdoptAsync(run, sources, token);
    }

    private async Task AdoptAsync(SavedLogAnalysis run, SavedLogSource[] sources, CancellationToken token)
    {
        ResetSelection();
        _run?.Dispose();
        _run = run;
        _files = sources;
        _dirty = false;
        if (_closed) return;
        Protocol.SelectedIndex = ProtocolIndex;
        OnlyErrors.IsChecked = false;
        RefreshFilters();
        long row = Math.Clamp(Row, 1, Math.Max(1, run.Source.Rows));
        await ShowPageAsync(Math.Min(_offset, row - 1), row, token);
        await ShowPanelAsync(token);
    }

    private void ResetSelection()
    {
        _returnTo = null;
        ReturnToResults.Visibility = Visibility.Collapsed;
        _selection = null;
        _search?.Dispose();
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
        if (sender == Stop) { _work?.Cancel(); return; }
        if (sender == Navigate || sender == CloseGo)
        {
            GoBar.Visibility = sender == Navigate && GoBar.Visibility == Visibility.Collapsed
                ? Visibility.Visible : Visibility.Collapsed;
            if (GoBar.Visibility == Visibility.Visible) { Target.Focus(FocusState.Programmatic); Target.SelectAll(); }
            return;
        }
        if (_work != null)
        {
            if (_preview is { } preview && _previewRead.IsCompleted &&
                (sender == First || sender == Prev || sender == Next || sender == Last || sender == Go))
                _previewRead = PreviewPageAsync(preview, sender, _work.Token);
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
                await BuildAsync(files, _run?.Source.Mode ?? new(false, false), _run?.Packets?.Kind, token);
            }, true);
            return;
        }
        if (_run is null) return;
        bool scan = sender == RunSearch || sender == Recheck || sender == AnalyzePackets || sender == Export || sender == Marker || sender == Go;
        _ = Execute(token => HandleAsync(sender, token), scan);
    }
}

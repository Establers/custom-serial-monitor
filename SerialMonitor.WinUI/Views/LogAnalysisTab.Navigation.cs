using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services.LogAnalysis;
using static SerialMonitor.WinUI.ReviewText;

namespace SerialMonitor.WinUI;

public sealed partial class LogAnalysisTab
{
    private sealed record DisplayRow(long Id, string Number, string Prefix, string Body, LogRule? Rule, int File,
        long Line, DateTimeOffset? At, RecordIssue Issue, string Direction)
    {
        public Brush? Ink { get; set; }
        public Brush? Fill { get; set; }
        public FontFamily? Face { get; set; }
        public double Size { get; set; }
        private string? _display;
        public string Display => _display ??= Prefix + Body;
        public string Time => At?.ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "—";
    }

    private readonly AnalysisScrollList _raw;
    private readonly AnalysisScrollList _results;
    private DisplayRow? SelectedRecord => _raw.Selected as DisplayRow;
    private long Row => SelectedRecord?.Id ?? 0;
    private long Available => _selection?.Count ?? _run?.Source.Rows ?? 0;
    private RuleResult[] _filters = [];
    private (MatchedRows Rows, long Offset, long Rank, DisplayRow? Item, int FilterIndex)? _returnTo;

    private void ShowRange(long top, int visible, long total)
    {
        First.IsEnabled = total > 0 && (top > 0 || _raw.SelectedRank != 0);
        Last.IsEnabled = total > 0 && (top + visible < total || _raw.SelectedRank != total - 1);
        RangeText.Text = total == 0 ? Get("NotFound") : Range(top, visible, total);
    }

    private static string Range(long top, int visible, long total) => total == 0 ? "0" :
        $"{top + 1:N0}–{top + visible:N0} / {total:N0}";

    private void ScrollBusyChanged()
    {
        if (_closed || _work != null) return;
        bool busy = _raw.Slow || _results.Slow;
        Stop.Visibility = Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = busy;
        if (busy) { Stop.IsEnabled = true; Summary.Text = Get("Reading"); }
        else UpdateSummary();
    }

    private async Task PreviewAsync(SavedLogAnalysis run, long row, CancellationToken token)
    {
        try
        {
            long count = run.Source.Rows;
            if (count == 0) return;
            long offset = _raw.Bounds(count).Anchor(row - 1);
            var data = await LoadRowsAsync(run, null, offset, token, preview: true);
            if (_closed || token.IsCancellationRequested || _preview != run) return;
            await _raw.Suspend();
            if (_closed || token.IsCancellationRequested || _preview != run) return;
            DisplayRows(data, offset, run.Source.Rows, row, run);
            _raw.Resume();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closed) ReportError(ex.Message); }
    }

    private Task<DisplayRow[]> LoadRowsAsync(SavedLogAnalysis run, MatchedRows? selection, long offset,
        CancellationToken token, bool preview = false, RecordedRules? rules = null)
    {
        // Capture the current size on the dispatcher, including tall windows
        // that can show more than a single initial read.
        int take = _raw.ReadSize;
        return Task.Run(() => ReadRows(run, selection, offset, token, preview, rules, take), token);
    }

    private static DisplayRow[] ReadRows(SavedLogAnalysis run, MatchedRows? selection, long offset,
        CancellationToken token, bool preview, RecordedRules? rules, int take, bool scrolling = false)
    {
        token.ThrowIfCancellationRequested();
        int n = (int)Math.Clamp((selection?.Count ?? run.Source.Rows) - offset, 0, take);
        var ids = selection?.Page(offset, n);
        var rows = new DisplayRow[n];
        using var cursor = run.Source.OpenCursor(token);
        var highlight = preview ? null : (rules ?? run.Rules).CreateHighlighter(token);
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var r = cursor.Preview(ids?[i] ?? offset + i + 1, scrolling);
            var prefix = r.At is { } time ? $"[{time:yyyy-MM-dd HH:mm:ss.fff}] {r.Direction} " : "";
            rows[i] = new(r.Number, $"{r.Number:N0}", prefix,
                (r.Issue == RecordIssue.None ? "" : "⚠ ") + Printable(r.Body, int.MaxValue),
                highlight?.Invoke(r.Number), r.File, r.LineNumber, r.At, r.Issue, r.Direction);
        }
        return rows;
    }

    private readonly Dictionary<(string Foreground, string Background, bool Light), (Brush Ink, Brush Fill)> _brushes = new();

    private void PrepareRow(object item)
    {
        var record = (DisplayRow)item;
        var rule = record.Rule;
        string text = RuleColors.Key(rule?.ForegroundColor, false);
        string fill = RuleColors.Key(rule?.BackgroundColor, true);
        bool light = ActualTheme == ElementTheme.Light;
        if (!_brushes.TryGetValue((text, fill, light), out var brushes))
        {
            var pair = RuleColors.Preview(text, fill, light);
            brushes = (new SolidColorBrush(pair.Foreground),
                new SolidColorBrush(fill == RuleColors.None ? Microsoft.UI.Colors.Transparent : pair.Background));
            _brushes[(text, fill, light)] = brushes;
        }
        record.Ink = brushes.Ink;
        record.Fill = brushes.Fill;
        record.Face = _font;
        record.Size = _fontSize;
    }

    private void DisplayRows(DisplayRow[] rows, long offset, long total, long target, SavedLogAnalysis? preview = null,
        long savedRank = -1, DisplayRow? savedItem = null)
    {
        var run = preview ?? _run!;
        var selection = preview == null ? _selection : null;
        int selected = target == -1 ? rows.Length - 1 : Array.FindIndex(rows, r => r.Id == target);
        if (selected < 0 && rows.Length > 0) selected = 0;
        _raw.Bind(total, offset, rows, selected, async (start, count, token) =>
            await Task.Run(() => ReadRows(run, selection, start, token, preview != null, null, count, scrolling: true), token),
            savedRank, savedItem);
        UpdateLocation();
        Within.IsEnabled = All.IsEnabled = selection != null;
        All.Visibility = selection != null ? Visibility.Visible : Visibility.Collapsed;
        if (selection == null) Within.IsChecked = false;
    }

    private async Task ShowRowsAsync(long offset, long target, CancellationToken token)
    {
        var run = _run!;
        long count = Available;
        offset = _raw.Bounds(count).Clamp(offset);
        var selection = _selection;
        var rows = await LoadRowsAsync(run, selection, offset, token);
        token.ThrowIfCancellationRequested();
        DisplayRows(rows, offset, count, target);
    }

    private async Task RevealAsync(long id, CancellationToken token)
    {
        if (id < 1 || id > _run!.Source.Rows) { Notice.Text = Get("NotFound"); return; }
        var offset = _raw.Bounds(_run.Source.Rows).Anchor(id - 1);
        var run = _run;
        var page = await LoadRowsAsync(run, null, offset, token);
        token.ThrowIfCancellationRequested();
        if (_selection != null)
        {
            int filterIndex = Array.FindIndex(_filters, f => ReferenceEquals(f.Rows, _selection)) + 1;
            _returnTo = (_selection, _raw.Top, _raw.SelectedRank, SelectedRecord, filterIndex);
            ReturnToResults.Visibility = Visibility.Visible;
            _selection = null;
            _binding = true;
            Filter.SelectedIndex = 0;
            _binding = false;
        }
        DisplayRows(page, offset, run.Source.Rows, id);
    }

    private void Raw_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_raw == null || _raw.Changing) return;
        _raw.SelectCurrent();
        UpdateLocation();
    }

    private void UpdateLocation()
    {
        if (SelectedRecord is not { } row) { Location.Text = ""; return; }
        var warning = row.Issue == RecordIssue.None ? "" : "  ·  " + Get(row.Issue.ToString());
        Location.Text = $"{Get("Selection")}  #{row.Id:N0}" +
            (_files.Length == 1 ? "" : $"   ·   {_files[row.File].Name} #{row.Line:N0}") + warning;
        AppToolTipService.SetToolTip(Location, $"{_files[row.File].Name}  ·  #{row.Line:N0}{warning}\n{row.Body}");
    }

    private async Task LoadDetailAsync(DisplayRow row, CancellationToken token)
    {
        var run = _run!;
        string text = await Task.Run(() =>
        {
            using var cursor = run.Source.OpenCursor(token);
            return Printable(cursor.Read(row.Id).Body, 32_768);
        }, token);
        token.ThrowIfCancellationRequested();
        if (Row == row.Id && !_closed)
        {
            var warning = row.Issue == RecordIssue.None ? "" : "  ·  " + Get(row.Issue.ToString());
            var body = new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = _font, FontSize = _fontSize, Text = row.Prefix + text };
            await ShowDialogAsync(new ContentDialog { Title = Get("OpenRecord") + $"  #{row.Id:N0}{warning}",
                Content = new ScrollViewer { Content = body, MaxHeight = 360 },
                CloseButtonText = Get("Close"), Style = (Style)Application.Current.Resources["CompactContentDialogStyle"] });
        }
    }

    private void Raw_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args) => Dispatch(DetailButton);

    private void Tab_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || HasDialog) return;
        if (AppShortcuts.Matches(AppShortcutAction.SearchFocus, args.Key)) Dispatch(Find);
        else if (AppShortcuts.Matches(AppShortcutAction.GoTo, args.Key)) Dispatch(Navigate);
        else if (AppShortcuts.Matches(AppShortcutAction.EditorCancel, args.Key) && GoBar.Visibility == Visibility.Visible) Dispatch(CloseGo);
        else return;
        args.Handled = true;
    }

    private void RefreshFilters()
    {
        _binding = true;
        _filters = _run!.Rules.Results.Where(r => r.Rule.UseAsViewFilter).ToArray();
        Filter.ItemsSource = _filters.Select(r => $"{RuleName(r.Rule)} ({r.Rows.Count:N0})").Prepend(Get("FilterAll")).ToArray();
        Filter.SelectedIndex = 0;
        _binding = false;
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_binding || _run == null || _work != null) return;
        var selected = Filter.SelectedIndex;
        _ = Execute(async token =>
        {
            try
            {
                if (selected <= 0) { await RevealAsync(Math.Max(1, Row), token); return; }
                var filter = _filters[selected - 1].Rows;
                var run = _run;
                var page = await LoadRowsAsync(run, filter, 0, token);
                token.ThrowIfCancellationRequested();
                _returnTo = null;
                ReturnToResults.Visibility = Visibility.Collapsed;
                _selection = filter;
                DisplayRows(page, 0, filter.Count, 0);
            }
            finally
            {
                if (!_closed)
                {
                    _binding = true;
                    Filter.SelectedIndex = Array.FindIndex(_filters, f => ReferenceEquals(f.Rows, _selection)) + 1;
                    _binding = false;
                }
            }
        });
    }

    private async Task SearchAsync(bool markers, CancellationToken token)
    {
        string query = Query.Text;
        if (!markers && query.Length == 0) { Query.Focus(FocusState.Programmatic); return; }
        bool sensitive = Case.IsChecked == true;
        var within = Within.IsChecked == true ? _selection : null;
        var run = _run!;
        var results = await Task.Run(() => run.Search(query, sensitive, within, UpdateRows, token, markers), token);
        DisplayRow[] first;
        try
        {
            first = await LoadRowsAsync(run, results, 0, token);
            Publish(token);
        }
        catch { Retire(results); throw; }
        ResetSelection();
        _selection = _search = results;
        DisplayRows(first, 0, results.Count, 0);
        _searchOffset = 0;
        ToolTabs.SelectedItem = SearchMode;
        await ShowPanelAsync(token, searchPage: first);
    }

    private async Task GoAsync(CancellationToken token)
    {
        var target = Target.Text.Trim();
        if (!long.TryParse(target, NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var id))
        {
            var run = _run!;
            int hash = target.LastIndexOf('#');
            if (hash > 0 && long.TryParse(target[(hash + 1)..], out long line))
                id = run.Source.FileRow(target[..hash].Trim(), line);
            else if (DateTime.TryParseExact(target, new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                id = await Task.Run(() => { using var cursor = run.Source.OpenCursor(token); return cursor.AtTime(at, token); }, token);
            else { Notice.Text = Get("GoHint"); return; }
        }
        await RevealAsync(id, token);
        if (id >= 1 && id <= _run!.Source.Rows) GoBar.Visibility = Visibility.Collapsed;
    }

    private async Task ExportAsync(CancellationToken token)
    {
        if (Available == 0) { Notice.Text = Get("NotFound"); return; }
        var path = await DestinationPicker.PickLogAsync(WinRT.Interop.WindowNative.GetWindowHandle(_host),
            $"analysis-{DateTime.Now:yyyyMMdd-HHmmss}.log", Get("Title"), "Log", Get("Save"));
        if (string.IsNullOrWhiteSpace(path)) return;
        token.ThrowIfCancellationRequested();
        if (await Task.Run(() => File.Exists(path), token)) { Notice.Text = Get("NewFileOnly"); return; }
        var run = _run!;
        long count = Available;
        var selected = _selection;
        await Task.Run(() => run.ExportAsync(path, selected, v => SetProgress(new(v, count, v, 0, 0)), token), token);
        if (!_closed) Notice.Text = $"{Get("Saved")}  ·  {path}";
    }
}

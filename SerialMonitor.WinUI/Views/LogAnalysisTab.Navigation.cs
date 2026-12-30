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
        public string Display => Prefix + Body;
        public string Time => At?.ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) ?? "—";
    }

    private long _offset;
    private long Row => (RawRows.SelectedItem as DisplayRow)?.Id ?? 0;
    private long Available => _selection?.Count ?? _run?.Source.Rows ?? 0;
    private RuleResult[] _filters = [];
    private (MatchedRows Rows, long Offset, long Selected, int FilterIndex)? _returnTo;

    private async Task PreviewPageAsync(SavedLogAnalysis run, Control action, CancellationToken token)
    {
        try
        {
            long rows = run.Source.Rows;
            if (rows == 0) return;
            long offset = action == First ? 0 : action == Last ? (rows - 1) / PageSize * PageSize :
                action == Next ? _offset + PageSize : _offset - PageSize;
            long target = 0;
            if (action == Go)
            {
                if (!long.TryParse(Target.Text, out target) || target < 1 || target > rows)
                { Notice.Text = Get("PreviewLimit"); return; }
                offset = target - 1;
            }
            offset = Math.Clamp(offset, 0, rows - 1);
            var page = await Task.Run(() => ReadPage(run, null, offset, token, true), token);
            if (!_closed && !token.IsCancellationRequested && _preview == run)
                DisplayPage(page, offset, run.Source.Rows, target);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closed) ReportError(ex.Message); }
    }

    private static DisplayRow[] ReadPage(SavedLogAnalysis run, MatchedRows? selection, long offset,
        CancellationToken token, bool preview = false, RecordedRules? rules = null)
    {
        int n = (int)Math.Clamp((selection?.Count ?? run.Source.Rows) - offset, 0, PageSize);
        var ids = selection?.Page(offset, n);
        var rows = new DisplayRow[n];
        using var cursor = run.Source.OpenCursor(token);
        var highlight = preview ? null : (rules ?? run.Rules).CreateHighlighter(token);
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var r = cursor.Read(ids?[i] ?? offset + i + 1);
            var prefix = r.Line == null ? "" : $"[{r.Line.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] {r.Line.DirectionText} ";
            rows[i] = new(r.Number, $"{r.Number:N0}", prefix,
                (r.Issue == RecordIssue.None ? "" : "⚠ ") + Printable(r.Body),
                highlight?.Invoke(r.Number), r.File, r.LineNumber, r.Line?.Timestamp, r.Issue,
                r.Line?.DirectionText ?? "—");
        }
        return rows;
    }

    private void DisplayPage(DisplayRow[] rows, long offset, long total, long target)
    {
        bool light = ActualTheme == ElementTheme.Light;
        var normal = new SolidColorBrush(RuleColors.Resolve(RuleColors.Default, light, false));
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var item in rows)
        {
            item.Ink = normal;
            item.Face = _font;
            item.Size = _fontSize;
            item.Fill = clear;
            if (item.Rule is not { } rule) continue;
            var bg = RuleColors.Key(rule.BackgroundColor, true);
            var pair = RuleColors.Preview(RuleColors.Key(rule.ForegroundColor, false), bg, light);
            item.Ink = new SolidColorBrush(pair.Foreground);
            if (bg != RuleColors.None) item.Fill = new SolidColorBrush(pair.Background);
        }
        _offset = offset;
        RawRows.ItemsSource = rows;
        var selected = rows.FirstOrDefault(r => r.Id == target) ?? rows.FirstOrDefault();
        RawRows.SelectedItem = selected;
        if (selected != null) RawRows.ScrollIntoView(selected);
        else Location.Text = "";
        First.IsEnabled = Prev.IsEnabled = offset > 0;
        Next.IsEnabled = Last.IsEnabled = offset + rows.Length < total;
        RangeText.Text = total == 0 ? Get("NotFound") : $"{offset + 1:N0}–{offset + rows.Length:N0} / {total:N0}";
        Within.IsEnabled = All.IsEnabled = _selection != null;
        All.Visibility = _selection != null ? Visibility.Visible : Visibility.Collapsed;
        if (_selection == null) Within.IsChecked = false;
    }

    private async Task ShowPageAsync(long offset, long target, CancellationToken token)
    {
        var run = _run!;
        long count = Available;
        offset = Math.Clamp(offset, 0, Math.Max(0, count - 1));
        var selection = _selection;
        var rows = await Task.Run(() => ReadPage(run, selection, offset, token), token);
        token.ThrowIfCancellationRequested();
        DisplayPage(rows, offset, count, target);
    }

    private async Task RevealAsync(long id, CancellationToken token)
    {
        if (id < 1 || id > _run!.Source.Rows) { Notice.Text = Get("NotFound"); return; }
        var offset = Math.Max(0, id - PageSize / 3);
        var run = _run;
        var page = await Task.Run(() => ReadPage(run, null, offset, token), token);
        token.ThrowIfCancellationRequested();
        if (_selection != null)
        {
            // The combo already contains the new value when its event fires.
            int filterIndex = Array.FindIndex(_filters, f => ReferenceEquals(f.Rows, _selection)) + 1;
            _returnTo = (_selection, _offset, Row, filterIndex);
            ReturnToResults.Visibility = Visibility.Visible;
            _selection = null;
            _binding = true;
            Filter.SelectedIndex = 0;
            _binding = false;
        }
        DisplayPage(page, offset, run.Source.Rows, id);
    }

    private void Raw_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (RawRows.SelectedItem is not DisplayRow row) return;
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
                var page = await Task.Run(() => ReadPage(run, filter, 0, token), token);
                token.ThrowIfCancellationRequested();
                _returnTo = null;
                ReturnToResults.Visibility = Visibility.Collapsed;
                _selection = filter;
                DisplayPage(page, 0, filter.Count, 0);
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
            first = await Task.Run(() => ReadPage(run, results, 0, token), token);
            Publish(token);
        }
        catch { Retire(results); throw; }
        ResetSelection();
        _selection = _search = results;
        DisplayPage(first, 0, results.Count, 0);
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

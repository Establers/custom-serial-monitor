using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// Ordinary source and text files don't need a browser or a syntax tree.
// WinUI's multiline TextBox stores each paragraph separator as one CR.
public sealed partial class PlainTextEditor : UserControl
{
    private readonly List<int> _lines = [0];
    private readonly string _line = UiText.Get("SftpEditorLine", "Ln");
    private readonly string _column = UiText.Get("SftpEditorColumn", "Col");
    private ScrollViewer? _scroll;
    private string _original = "";
    private int _length;
    private bool _loading, _queued, _crlf, _bom, _limited;
    internal event Action<bool>? Changed;
    internal event Action<bool>? Limit;
    internal event Action? Save;

    internal static bool CanLayout(ReadOnlySpan<char> text)
    {
        const int maxLine = 4096;
        const int maxRows = 16000;
        var rows = 1;
        int end;
        while ((end = text.IndexOf('\n')) >= 0)
        {
            if (++rows > maxRows || end > maxLine) return false;
            text = text[(end + 1)..];
        }
        return text.Length <= maxLine;
    }

    internal PlainTextEditor()
    {
        InitializeComponent();
        Query.PlaceholderText = UiText.Get("SftpEditorFind", "Find in file");
        AutomationProperties.SetName(Query, Query.PlaceholderText);
        SshUi.LabelIcon(Previous, UiText.Get("SshPreviousMatch", "Previous"));
        SshUi.LabelIcon(Next, UiText.Get("SshNextMatch", "Next"));
        SshUi.LabelIcon(Dismiss, UiText.Get("DialogCancel", "Cancel"));
        Previous.Click += (_, _) => FindNext(true);
        Next.Click += (_, _) => FindNext(false);
        Dismiss.Click += (_, _) => HideSearch();
        Query.TextChanged += (_, _) => NoMatches.Visibility = Visibility.Collapsed;
        NoMatches.Text = UiText.Get("SshCommandNoMatches", "No matches.");
        PreviewKeyDown += KeyPressed;
        PlainText.BeforeTextChanging += BeforeChange;
        PlainText.TextChanging += (_, _) =>
        {
            if (_loading) return;
            var text = PlainText.Text;
            IndexLines(text);
            Changed?.Invoke(text != _original);
        };
        PlainText.SelectionChanged += (_, _) => Schedule();
        PlainText.SizeChanged += (_, _) => Schedule();
        PlainText.Loaded += (_, _) =>
        {
            if (_scroll is null && FindScroll(PlainText) is { } scroll)
            {
                _scroll = scroll;
                scroll.ViewChanged += Scrolled;
            }
            Schedule();
        };
    }

    private void Scrolled(object? sender, ScrollViewerViewChangedEventArgs args) => Schedule();

    internal void Release()
    {
        if (_scroll is not null) _scroll.ViewChanged -= Scrolled;
        _scroll = null;
        Changed = Limit = null;
        Save = null;
        _loading = true;
        _original = PlainText.Text = "";
        PlainText.ClearUndoRedoHistory();
    }

    internal bool TryLoadFile(RemoteTextFile file, string format)
    {
        _loading = true;
        try
        {
            FindRow.Visibility = Visibility.Collapsed;
            Query.Text = "";
            _limited = false;
            _crlf = file.NewLine == "\r\n";
            _bom = file.Bom;
            Format.Text = format;
            AutomationProperties.SetName(PlainText, file.Entry.Name);
            _original = file.Text.Replace('\n', '\r');
            PlainText.Text = _original;
            // Do not let normalization by the native control silently change a file.
            if (PlainText.Text != _original) return false;
            PlainText.Select(0, 0);
            PlainText.ClearUndoRedoHistory();
            PlainText.IsReadOnly = false;
            _scroll?.ChangeView(0, 0, null, true);
            IndexLines(_original);
            return true;
        }
        finally { _loading = false; }
    }

    private void BeforeChange(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (_loading) return;
        var text = args.NewText;
        var budget = RemoteTextFile.MaxBytes - (_bom ? 3 : 0);
        args.Cancel = text.Length >= budget ||
            Encoding.UTF8.GetByteCount(text) + (_crlf ? text.AsSpan().Count('\r') : 0) >= budget;
        // Saving or reporting a conflict can replace the notice between two
        // rejected edits. Each rejection must show its own warning.
        if (args.Cancel || _limited) Limit?.Invoke(_limited = args.Cancel);
    }

    internal string Snapshot()
    {
        PlainText.IsReadOnly = true;
        return PlainText.Text.Replace('\r', '\n');
    }

    internal void Finish(bool saved)
    {
        if (saved) _original = PlainText.Text;
        PlainText.IsReadOnly = false;
    }

    internal void FocusDocument() => PlainText.Focus(FocusState.Programmatic);

    internal void Find()
    {
        FindRow.Visibility = Visibility.Visible;
        if (PlainText.SelectionLength is > 0 and <= 256 && !PlainText.SelectedText.Contains('\r'))
            Query.Text = PlainText.SelectedText;
        Query.Focus(FocusState.Programmatic);
        Query.SelectAll();
    }

    private void HideSearch()
    {
        FindRow.Visibility = Visibility.Collapsed;
        FocusDocument();
    }

    private void KeyPressed(object sender, KeyRoutedEventArgs e)
    {
        bool Match(AppShortcutAction action) => AppShortcuts.Matches(action, e.Key);
        var searching = FindRow.Visibility == Visibility.Visible;
        var input = Query.FocusState != FocusState.Unfocused;
        if (Match(AppShortcutAction.SftpSave)) { if (!e.KeyStatus.WasKeyDown) Save?.Invoke(); }
        else if (Match(AppShortcutAction.SearchFocus)) Find();
        else if (searching && Match(AppShortcutAction.SearchCancel)) HideSearch();
        else if (Match(AppShortcutAction.SearchPrevious) || input && Match(AppShortcutAction.SearchSubmitPrevious)) FindNext(true);
        else if (Match(AppShortcutAction.SearchNext) || input && Match(AppShortcutAction.SearchSubmitNext)) FindNext(false);
        else return;
        e.Handled = true;
    }

    private void FindNext(bool previous)
    {
        var query = Query.Text;
        if (query.Length == 0) { Find(); return; }
        var text = PlainText.Text;
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var start = PlainText.SelectionStart;
        var match = previous
            ? text.AsSpan(0, start).LastIndexOf(query, comparison)
            : text.IndexOf(query, start + PlainText.SelectionLength, comparison);
        if (match < 0) match = previous ? text.LastIndexOf(query, comparison) : text.IndexOf(query, comparison);
        NoMatches.Visibility = match < 0 ? Visibility.Visible : Visibility.Collapsed;
        if (match < 0) return;
        PlainText.Select(match, query.Length);
        if (_scroll is not { } scroll) return;
        var rect = PlainText.GetRectFromCharacterIndex(match, false);
        var end = PlainText.GetRectFromCharacterIndex(match + query.Length - 1, true);
        var x = rect.X - scroll.HorizontalOffset;
        var y = rect.Y - scroll.VerticalOffset;
        scroll.ChangeView(x < 0 || end.Right - scroll.HorizontalOffset > scroll.ViewportWidth ? Math.Max(0, rect.X - 20) : null,
            y < 0 || y + rect.Height > scroll.ViewportHeight ? Math.Max(0, rect.Y - scroll.ViewportHeight / 2) : null, null, true);
    }

    private static ScrollViewer? FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindScroll(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    private void IndexLines(string text)
    {
        _length = text.Length;
        _lines.Clear();
        _lines.Add(0);
        for (int i = 0, next; (next = text.IndexOf('\r', i)) >= 0; i = next + 1)
            _lines.Add(next + 1);
        Schedule();
    }

    private void Schedule()
    {
        if (_queued || _scroll is null) return;
        _queued = DispatcherQueue.TryEnqueue(RenderNumbers);
    }

    // Recycle just the visible labels and use actual text geometry, including
    // rows whose height changes due to font fallback or display scaling.
    private void RenderNumbers()
    {
        _queued = false;
        if (!IsLoaded || _scroll is not { } scroll || Numbers.ActualHeight <= 0 || Numbers.ActualWidth <= 8) return;
        var offset = PlainText.SelectionStart;
        var index = _lines.BinarySearch(offset);
        var active = index >= 0 ? index : ~index - 1;
        Position.Text = $"{_line} {active + 1}  ·  {_column} {offset - _lines[active] + 1}";
        var viewport = new Rect(0, 0, Stripe.ActualWidth, Stripe.ActualHeight);
        if (Stripe.Clip?.Rect != viewport)
        {
            Numbers.Clip = new RectangleGeometry { Rect = viewport };
            Stripe.Clip = new RectangleGeometry { Rect = viewport };
        }
        var top = scroll.TransformToVisual(Numbers).TransformPoint(default).Y + PlainText.Padding.Top - scroll.VerticalOffset;
        Rect Bounds(int line)
        {
            var start = _lines[line];
            if (start < _length) return PlainText.GetRectFromCharacterIndex(start, false);
            // WinUI expects a character, not the insertion position beyond EOF.
            if (_length == 0) return new Rect(0, 0, 0, PlainText.FontSize * 1.2);
            var last = PlainText.GetRectFromCharacterIndex(_length - 1, false);
            return new Rect(0, last.Bottom, 0, last.Height);
        }
        var low = 0;
        var high = _lines.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (Bounds(mid).Bottom + top < 0) low = mid + 1;
            else high = mid;
        }
        var used = 0;
        CurrentLine.Visibility = Visibility.Collapsed;
        for (var i = low; i < _lines.Count && used < 256; i++)
        {
            var bounds = Bounds(i);
            var y = bounds.Y + top;
            if (y > viewport.Height) break;
            if (used == Numbers.Children.Count)
                Numbers.Children.Add(new TextBlock { FontFamily = PlainText.FontFamily, FontSize = 13, TextAlignment = TextAlignment.Right });
            var label = (TextBlock)Numbers.Children[used++];
            label.Text = (i + 1).ToString();
            label.Width = Numbers.ActualWidth - 8;
            label.Opacity = i == active ? 1 : .72;
            label.Visibility = Visibility.Visible;
            Canvas.SetTop(label, y);
            if (i != active) continue;
            CurrentLine.Width = viewport.Width;
            CurrentLine.Height = bounds.Height;
            Canvas.SetTop(CurrentLine, y);
            CurrentLine.Visibility = Visibility.Visible;
        }
        for (; used < Numbers.Children.Count; used++) Numbers.Children[used].Visibility = Visibility.Collapsed;
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI;

// Ordinary source and text files don't need a browser or a syntax tree.
// WinUI's multiline TextBox stores each paragraph separator as one CR.
public sealed partial class PlainTextEditor : UserControl
{
    private PlainTextDocument _document = new("", false, false);
    private PlainTextDocument.Window _view;
    private int _start, _end, _revision;
    private readonly string _line = UiText.Get("SftpEditorLine", "Ln");
    private readonly string _column = UiText.Get("SftpEditorColumn", "Col");
    private ScrollViewer? _scroll;
    private bool _loading, _queued, _limited, _composing, _pending;
    internal event Action<bool>? Changed;
    internal event Action<bool>? Limit;
    internal event Action<string>? Error;
    internal event Action? Save;
    internal event Action? Jump;
    internal int CurrentLineNumber => _document.Row(SelectionCaret) + 1;
    internal int LineCount => _document.Rows;

    private void JumpClick(object sender, RoutedEventArgs e) => Jump?.Invoke();

    internal void GoToLine(int number)
    {
        if (_pending || _loading || _composing || number < 1 || number > LineCount) return;
        var offset = _document.Start(number - 1);
        FocusDocument();
        Reveal(offset, offset);
    }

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
        SshUi.LabelIcon(JumpToLine, RemoteEditorTab.JumpLabel);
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
        PlainText.TextChanging += (_, _) => TextChanged();
        void ClearOffset(object sender, PointerRoutedEventArgs args) => _windowOffset = null;
        PlainText.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(ClearOffset), true);
        PlainText.AddHandler(PointerPressedEvent, new PointerEventHandler(ClearOffset), true);
        PlainText.SelectionChanged += (_, _) => SelectionChanged();
        PlainText.TextCompositionStarted += (_, _) => _composing = true;
        PlainText.TextCompositionEnded += (_, _) => { _composing = false; Schedule(); };
        PlainText.Paste += async (_, e) =>
        {
            e.Handled = true;
            await PasteAsync(null);
        };
        // TextBox's own Select All and undo stack cover only the current window.
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => PopulateMenu(menu);
        PlainText.ContextFlyout = menu;
        PlainText.SelectionFlyout = menu;
        PlainText.CopyingToClipboard += (_, e) =>
        {
            if (SelectionClipped) { e.Handled = true; CopySelection(false); }
        };
        PlainText.CuttingToClipboard += (_, e) =>
        {
            if (SelectionClipped) { e.Handled = true; CopySelection(true); }
        };
        Rows.Scroll += (_, args) => ScrollToRow((int)Math.Round(args.NewValue));
        PlainText.SizeChanged += (_, _) => Schedule();
        PlainText.Loaded += (_, _) =>
        {
            if (_scroll is null && FindScroll(PlainText) is { } scroll)
            {
                _scroll = scroll;
                scroll.BringIntoViewOnFocusChange = false;
                scroll.ViewChanged += Scrolled;
            }
            Schedule();
        };
    }

    internal void Release()
    {
        _windowOffset = null;
        if (_scroll is not null) _scroll.ViewChanged -= Scrolled;
        _scroll = null;
        Changed = Limit = null;
        Error = null;
        Save = Jump = null;
        _loading = true;
        _pending = false;
        _view = default;
        _document = new("", false, false);
        PlainText.Text = "";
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
            _document = new(file.Text, file.NewLine == "\r\n", file.Bom);
            _start = _end = 0;
            _pending = _composing = false;
            Format.Text = format;
            AutomationProperties.SetName(PlainText, file.Entry.Name);
            PlainText.IsReadOnly = false;
            SetWindow(0);
            _scroll?.ChangeView(0, 0, null, true);
            return PlainText.Text == _view.Text;
        }
        finally { _loading = false; }
    }

    private void BeforeChange(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (_loading) return;
        if (_pending || PlainText.IsReadOnly) { args.Cancel = true; return; }
        var edit = _document.Difference(_view, args.NewText, _start, _end);
        if (!_document.Fits(edit))
        {
            // A save or conflict may have replaced a previous limit warning.
            args.Cancel = true;
            Limit?.Invoke(_limited = true);
            return;
        }

        if (SelectionClipped || edit.Inserted.Length > 16384 || edit.Inserted.AsSpan().Count('\r') > 128)
        {
            // Let WinUI finish its change callback before replacing the window.
            // The document is already current if save/close runs before layout.
            args.Cancel = true;
            _document.Apply(edit);
            _start = _end = edit.End;
            _pending = true;
            PublishChange();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pending) return;
                _pending = false;
                Reveal(_start, _end, refresh: true);
            });
        }
    }

    private void TextChanged()
    {
        if (_loading || _pending) return;
        _windowOffset = null;
        var next = PlainText.Text;
        var edit = _document.Difference(_view, next, _start, _end);
        _document.Apply(edit);
        _view = _view with { Text = next };
        _start = _end = edit.End;
        PublishChange();
    }

    private void PublishChange()
    {
        _revision++;
        if (_limited) Limit?.Invoke(_limited = false);
        Changed?.Invoke(_document.Dirty);
        Schedule();
    }

    private void Step(bool redo)
    {
        if (PlainText.IsReadOnly || _pending || _document.Step(redo) is not { } edit) return;
        Reveal(edit.End, edit.End, refresh: true);
        PublishChange();
    }

    internal string Snapshot()
    {
        PlainText.IsReadOnly = true;
        return _document.Snapshot();
    }

    internal void Finish(bool saved)
    {
        if (saved) _document.Saved();
        PlainText.IsReadOnly = false;
    }

    internal void FocusDocument() => PlainText.Focus(FocusState.Programmatic);

    internal void Find()
    {
        FindRow.Visibility = Visibility.Visible;
        if (!SelectionClipped && PlainText.SelectionLength is > 0 and <= 256 && !PlainText.SelectedText.Contains('\r'))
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
        _windowOffset = null;
        var modifiers = SavedCommandShortcut.ReadModifiers();
        bool Match(AppShortcutAction action) => AppShortcuts.Catalog.Matches(action, e.Key, modifiers);
        var searching = FindRow.Visibility == Visibility.Visible;
        var input = Query.FocusState != FocusState.Unfocused;
        if (Match(AppShortcutAction.SftpSave)) { if (!e.KeyStatus.WasKeyDown) Save?.Invoke(); }
        else if (Match(AppShortcutAction.SearchFocus)) Find();
        else if (searching && Match(AppShortcutAction.SearchCancel)) HideSearch();
        else if (Match(AppShortcutAction.SearchPrevious) || input && Match(AppShortcutAction.SearchSubmitPrevious)) FindNext(true);
        else if (Match(AppShortcutAction.SearchNext) || input && Match(AppShortcutAction.SearchSubmitNext)) FindNext(false);
        else if (input || _composing || _pending) return;
        else if (Match(AppShortcutAction.DocumentUndo)) Step(false);
        else if (Match(AppShortcutAction.DocumentRedo)) Step(true);
        else if (Match(AppShortcutAction.DocumentSelectAll)) Reveal(0, _document.Length);
        else if (Match(AppShortcutAction.DocumentStart)) Reveal(0, 0);
        else if (Match(AppShortcutAction.DocumentEnd)) Reveal(_document.Length, _document.Length);
        else if (Match(AppShortcutAction.DocumentSelectStart)) Reveal(0, SelectionAnchor, atStart: true);
        else if (Match(AppShortcutAction.DocumentSelectEnd)) Reveal(SelectionAnchor, _document.Length);
        else
        {
            if (_start > _view.End || _end < _view.Start) Reveal(_start, _end, atStart: _caretAtStart);
            return;
        }
        e.Handled = true;
    }

    private void FindNext(bool previous)
    {
        var query = Query.Text;
        if (query.Length == 0) { Find(); return; }
        var text = _document.Text(0, _document.Length);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var match = previous
            ? text.AsSpan(0, _start).LastIndexOf(query, comparison)
            : text.IndexOf(query, _end, comparison);
        if (match < 0) match = previous ? text.LastIndexOf(query, comparison) : text.IndexOf(query, comparison);
        NoMatches.Visibility = match < 0 ? Visibility.Visible : Visibility.Collapsed;
        if (match >= 0) Reveal(match, match + query.Length);
    }

    private void CopySelection(bool cut)
    {
        if (_end <= _start || cut && PlainText.IsReadOnly) return;
        var text = _document.Text(_start, _end - _start);
        try
        {
            var data = new DataPackage();
            data.SetText(text.Replace("\r", "\r\n", StringComparison.Ordinal));
            Clipboard.SetContent(data);
        }
        catch (Exception ex) { Error?.Invoke(UiText.Get("TerminalCopy", "Copy") + " · " + ex.Message); return; }
        if (!cut) return;
        _document.Apply(new(_start, text, ""));
        Reveal(_start, _start, refresh: true);
        PublishChange();
    }

    private void PopulateMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        void Add(StandardUICommandKind kind, AppShortcutAction key, bool enabled, Action run)
        {
            var item = new MenuFlyoutItem
            {
                Text = new StandardUICommand(kind).Label,
                KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(key)[0],
                IsEnabled = enabled
            };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        var editable = !PlainText.IsReadOnly && !_pending;
        Add(StandardUICommandKind.Undo, AppShortcutAction.DocumentUndo, editable && _document.CanUndo, () => Step(false));
        Add(StandardUICommandKind.Redo, AppShortcutAction.DocumentRedo, editable && _document.CanRedo, () => Step(true));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(StandardUICommandKind.Cut, AppShortcutAction.SftpCut, editable && _start < _end, () => CopySelection(true));
        Add(StandardUICommandKind.Copy, AppShortcutAction.Copy, _start < _end, () => CopySelection(false));
        Add(StandardUICommandKind.Paste, AppShortcutAction.Paste, editable && PlainText.CanPasteClipboardContent,
            async () => await PasteAsync(null));
        Add(StandardUICommandKind.SelectAll, AppShortcutAction.DocumentSelectAll, _document.Length > 0,
            () => Reveal(0, _document.Length));
    }

    // BeforeTextChanging runs after the native control has processed the
    // clipboard data. Intercept Paste first so even a large paste is laid out
    // only once, and only for the visible rows.
    private async Task PasteAsync(DataPackageView? data)
    {
        if (_loading || _pending || PlainText.IsReadOnly) return;
        var document = _document;
        var version = _revision;
        var (start, end) = (_start, _end);
        try
        {
            data ??= Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            var text = await data.GetTextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (document != _document || _loading) return;
            if (version != _revision || start != _start || end != _end || PlainText.IsReadOnly)
            {
                Error?.Invoke(UiText.Get("SshPasteBusy", "Paste failed. Try again after the current input."));
                return;
            }
            if (text.Length == 0) return;
            // Even if every pair is CRLF, this cannot fit after normalization.
            if (text.Length >= 2 * RemoteTextFile.MaxBytes)
            {
                Limit?.Invoke(_limited = true);
                return;
            }
            var edit = new PlainTextDocument.Change(start, document.Text(start, end - start),
                text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r'));
            if (!document.Fits(edit)) { Limit?.Invoke(_limited = true); return; }
            document.Apply(edit);
            Reveal(edit.End, edit.End, refresh: true);
            PublishChange();
        }
        catch (Exception ex) { Error?.Invoke(UiText.Get("TerminalPaste", "Paste") + " · " + ex.Message); }
    }

    private static ScrollViewer? FindScroll(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindScroll(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class SshCommandPanel : UserControl
{
    internal SshPanelResize Resizer { get; }
    internal ResizeHandleControl ResizeHandle => Resizer.ResizeHandle;
    private readonly SshTab _tab;
    private readonly SshProfileStore _store;
    private readonly SshSession _session;
    private readonly CancellationToken _token;
    private const string ListTitle = "Quick Commands";
    private IReadOnlyList<SshCommand> _items = [];
    private SshCommand? _original;
    private SshCommand? _lastSent;
    private int _repeats;
    private bool _busy;
    private Control? _returnFocus;

    internal SshCommandPanel(SshTab tab, SshProfileStore store, SshSession session, CancellationToken token)
    {
        (_tab, _store, _session, _token) = (tab, store, session, token);
        InitializeComponent();
        Resizer = new(this, "SshCommandResize", UiText.Get("SshCommandResize", "Resize commands. Double-click to reset."));
        Heading.Text = ListTitle;
        AutomationProperties.SetName(Heading, UiText.Get("SshCommands", "Quick commands"));
        SshUi.LabelIcon(AddCommand, UiText.Get("SshCommandNew", "Add command"));
        SshUi.LabelIcon(HideCommands, UiText.Get("SshCommandHide", "Hide quick commands"));
        SshUi.LabelIcon(DeleteCommand, UiText.Get("SshCommandDelete", "Delete command"));
        Search.PlaceholderText = UiText.Get("SshCommandSearch", "Search by name or command");
        AutomationProperties.SetName(Search, Search.PlaceholderText);
        AutomationProperties.SetName(Commands, UiText.Get("SshSavedCommands", "Saved commands"));
        SshUi.LabelField(CommandName, CommandNameLabel, UiText.Get("DialogName", "Name"));
        SshUi.LabelField(CommandText, CommandTextLabel, UiText.Get("SshCommandLine", "Command"));
        Duplicate.Text = UiText.Get("SshCommandDuplicate", "This name is already in use.");
        SshUi.LabelIcon(CancelEdit, UiText.Get("DialogCancel", "Cancel"));
        CommandName.TextChanged += (_, _) => UpdateDraft();
        CommandText.TextChanged += (_, _) => UpdateDraft();
        SizeChanged += (_, args) =>
        {
            // Below the normal one-line form height, reclaim spacing before
            // scrolling the fields. The action row stays outside the viewport.
            var compact = args.NewSize.Height < 164;
            PanelLayout.Padding = new Thickness(11, compact ? 1 : 9, 11, compact ? 1 : 9);
            PanelLayout.RowSpacing = compact ? 2 : 10;
            EditorLayout.RowSpacing = compact ? 4 : 16;
        };
    }

    private void CommandActionChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Button button || args.NewValue is not SshCommand command) return;
        var label = button.Name == "RunCommand"
            ? $"{UiText.Get("SshCommandRun", "Run")} · {command.Text}"
            : button.Name == "CopyCommand" ? UiText.Get("SshCopyCommand", "Copy command")
            : $"{UiText.Get("SshCommandEdit", "Edit")} · {command.Name}";
        SshUi.LabelIcon(button, label);
    }

    internal async Task OpenAsync()
    {
        CloseSearch();
        if (Editor.Visibility == Visibility.Visible) return;
        Focus(FocusState.Programmatic);
        await RefreshAsync();
    }

    private void HideClick(object sender, RoutedEventArgs e) => _tab.HideCommands();

    // Track focus inside this SSH tab only. Clicking the terminal clears the
    // target even when the search row is still open. Never retain recycled rows.
    internal void RememberFocus(Control? source)
    {
        _returnFocus = source == Search || source == CommandName || source == CommandText || source == this
            ? source : null;
    }

    internal bool RestoreFocus() => Visibility == Visibility.Visible &&
        _returnFocus?.Focus(FocusState.Programmatic) == true;

    private void SearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Browse.Visibility != Visibility.Visible || e.Handled) return;
        if (AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key))
        {
            e.Handled = true;
            SearchRow.Visibility = Visibility.Visible;
            Search.Focus(FocusState.Programmatic);
            Search.SelectAll();
        }
        else if (SearchRow.Visibility == Visibility.Visible && AppShortcuts.Matches(AppShortcutAction.SearchCancel, e.Key))
        {
            e.Handled = true;
            Focus(FocusState.Programmatic);
            CloseSearch();
        }
    }

    private void CloseSearch()
    {
        SearchRow.Visibility = Visibility.Collapsed;
        Search.Text = "";
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => Filter();

    private void Filter()
    {
        var term = Search.Text.Trim();
        var matches = term.Length == 0 ? _items : _items.Where(item =>
            item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            item.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        Commands.ItemsSource = matches;
        _lastSent = null;
        var count = term.Length == 0 ? $"{_items.Count}" : $"{matches.Count} / {_items.Count}";
        Summary.Text = $"{UiText.Get("SshSavedCommands", "Saved commands")} · {count}";
        Empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _items.Count == 0
            ? UiText.Get("SshCommandEmpty", "Select + to save a command for this login.")
            : UiText.Get("SshCommandNoMatches", "No matching commands.");
    }

    private void Message(string text)
    {
        Notice.Text = text;
        Notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Summary.Visibility = text.Length == 0 && Browse.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private SshCommand? CurrentRow(object sender)
    {
        if (_busy || Browse.Visibility != Visibility.Visible ||
            sender is not Button { IsLoaded: true, DataContext: SshCommand command } button) return null;
        // A recycled or outgoing row must never run a command from the previous search.
        for (DependencyObject? node = button; node is not null && node != Commands; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ListViewItem row) continue;
            var index = Commands.IndexFromContainer(row);
            return index >= 0 && index < Commands.Items.Count && Commands.Items[index] is SshCommand current &&
                current == command ? command : null;
        }
        return null;
    }

    private async void CopyClick(object sender, RoutedEventArgs e) =>
        await CopyCommandAsync(sender, ClipboardTextCopy.CopyAsync);

    private async Task CopyCommandAsync(object sender, Func<string, CancellationToken, Task> copy)
    {
        if (CurrentRow(sender) is not { } command || _token.IsCancellationRequested) return;
        try
        {
            await copy(command.Text, _token);
            if (!_token.IsCancellationRequested && CurrentRow(sender) == command)
            {
                Message("");
                Summary.Text = UiText.Format("SshCommandCopied", "Copied · {0}", command.Name);
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_token.IsCancellationRequested) Message(ex.Message); }
    }

    private void RunClick(object sender, RoutedEventArgs e)
    {
        if (CurrentRow(sender) is not { } command || !Send(command.Text)) return;
        _repeats = command == _lastSent ? _repeats + 1 : 1;
        _lastSent = command;
        Summary.Text = UiText.Format("SshCommandRepeat", "Sent ×{0} · {1}", _repeats, command.Name);
    }

    private bool Send(string text)
    {
        var sent = !_token.IsCancellationRequested && _tab.SendCommand(_session, text);
        Message(sent ? "" : UiText.Get("SshSendFailed", "Could not queue the command."));
        return sent;
    }

    private void AddClick(object sender, RoutedEventArgs e) => Edit(null);

    private void EditClick(object sender, RoutedEventArgs e)
    {
        if (CurrentRow(sender) is { } command) Edit(command);
    }

    private void Edit(SshCommand? command)
    {
        _original = command;
        CommandName.Text = command?.Name ?? "";
        CommandText.Text = command?.Text ?? "";
        Heading.Text = command is null ? "New Command" : "Edit Command";
        AutomationProperties.SetName(Heading, command is null ? UiText.Get("SshCommandNew", "Add command") :
            UiText.Get("SshCommandEditor", "Edit command"));
        AddCommand.Visibility = Browse.Visibility = Visibility.Collapsed;
        DeleteCommand.Visibility = command is null ? Visibility.Collapsed : Visibility.Visible;
        Editor.Visibility = Visibility.Visible;
        Message("");
        UpdateDraft();
        (command is null ? CommandName : CommandText).Focus(FocusState.Programmatic);
    }

    private SshCommand Draft => new(CommandName.Text.Trim(), CommandText.Text);

    private void UpdateDraft()
    {
        var draft = Draft;
        var duplicate = draft.Name != _original?.Name && _items.Any(c => c.Name == draft.Name);
        Duplicate.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
        var copy = _original is not null && _original.Name != draft.Name;
        var caption = copy ? "Save Copy" : "Save";
        if (SaveCommand.Content as string != caption)
        {
            SaveCommand.Content = caption;
            SshUi.LabelIcon(SaveCommand, copy ? UiText.Get("SshCommandCopy", "Save copy") : UiText.Get("SshSave", "Save"));
        }
        SaveCommand.IsEnabled = !duplicate && draft != _original && draft.IsValid();
    }

    private void CancelClick(object sender, RoutedEventArgs e) => ShowList();

    private void ShowList()
    {
        _original = null;
        CommandName.Text = CommandText.Text = "";
        Heading.Text = ListTitle;
        AutomationProperties.SetName(Heading, UiText.Get("SshCommands", "Quick commands"));
        Editor.Visibility = Visibility.Collapsed;
        AddCommand.Visibility = Browse.Visibility = Visibility.Visible;
        Message("");
        if (Visibility != Visibility.Visible) return;
        if (SearchRow.Visibility == Visibility.Visible) Search.Focus(FocusState.Programmatic);
        else Focus(FocusState.Programmatic);
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        var command = Draft;
        if (command.IsValid()) await RefreshAsync(command.Name == _original?.Name ? _original : null, command);
    }

    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (_original is not { } command || _busy) return;
        try
        {
            var details = new TextBlock { Text = command.Name + "\n" + command.Text, TextWrapping = TextWrapping.Wrap };
            var dialog = SshUi.Dialog(this, UiText.Get("SshCommandDeletePrompt", "Delete this saved command?"),
                SshUi.Scroll(this, details),
                UiText.Get("DialogDelete", "Delete"));
            if (await _tab.ShowDialogAsync(dialog) == ContentDialogResult.Primary)
                await RefreshAsync(command, null);
        }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async Task RefreshAsync(SshCommand? expected = null, SshCommand? replacement = null)
    {
        if (_busy || _token.IsCancellationRequested) return;
        _busy = true;
        AddCommand.IsEnabled = Editor.IsEnabled = Commands.IsEnabled = false;
        Message("");
        try
        {
            var changing = expected is not null || replacement is not null;
            var profile = _session.Profile;
            var (ok, items) = await Task.Run(async () =>
            {
                var ok = !changing || await _store.TryChangeCommandAsync(profile, expected, replacement, _token);
                return (ok, await _store.CommandsAsync(profile, _token));
            }, _token);
            if (_token.IsCancellationRequested) return;
            _items = items;
            if (changing && ok)
            {
                ShowList();
                if (replacement is not null) Search.Text = "";
            }
            Filter();
            if (!ok)
            {
                UpdateDraft();
                Message(UiText.Get("SshCommandConflict", "The saved command changed. Cancel and reopen it, or save a copy."));
            }
            else if (replacement is not null && items.FirstOrDefault(c => c == replacement) is { } saved)
                Commands.ScrollIntoView(saved);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex) { Message(ex.Message); }
        finally
        {
            _busy = false;
            AddCommand.IsEnabled = Editor.IsEnabled = Commands.IsEnabled = true;
        }
    }
}

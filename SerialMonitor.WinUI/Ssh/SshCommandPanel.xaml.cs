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
    private readonly SshTab _tab;
    private readonly SshProfileStore _store;
    private readonly SshSession _session;
    private readonly CancellationToken _token;
    private IReadOnlyList<SshCommand> _items = [];
    private SshCommand? _original;
    private SshCommand? _lastSent;
    private int _repeats;
    private bool _busy, _composing;
    private string? _loadError;
    private Control? _returnFocus;
    private MenuFlyout? _menu;
    private bool Editing => Editor.Visibility == Visibility.Visible;

    internal SshCommandPanel(SshTab tab, SshProfileStore store, SshSession session, CancellationToken token)
    {
        (_tab, _store, _session, _token) = (tab, store, session, token);
        InitializeComponent();
        AutomationProperties.SetName(this, UiText.Get("SshCommands", "Quick commands"));
        SshUi.LabelIcon(AddCommand, UiText.Get("SshCommandNew", "Add command"));
        SshUi.LabelIcon(HideCommands, UiText.Get("SshCommandHide", "Close quick commands"));
        SshUi.LabelIcon(CommandActions, UiText.Get("SshCommandActions", "Manage selected command"));
        SshUi.LabelIcon(DeleteCommand, UiText.Get("SshCommandDelete", "Delete command"));
        AutomationProperties.SetName(Search, UiText.Get("SshCommandSearch", "Search by name or command"));
        AutomationProperties.SetName(Commands, UiText.Get("SshSavedCommands", "Saved commands"));
        SshUi.LabelField(CommandName, CommandNameLabel, UiText.Get("DialogName", "Name"));
        SshUi.LabelField(CommandText, CommandTextLabel, UiText.Get("SshCommandLine", "Command"));
        Duplicate.Text = UiText.Get("SshCommandDuplicate", "This name is already in use.");
        SshUi.LabelIcon(CancelEdit, UiText.Get("DialogCancel", "Cancel"));
        CommandName.TextChanged += (_, _) => UpdateDraft();
        CommandText.TextChanged += (_, _) => UpdateDraft();
        Search.TextCompositionStarted += (_, _) => _composing = true;
        Search.TextCompositionEnded += (_, _) => _composing = false;
        // Update synchronously so Enter can never execute a result from the previous query.
        Search.TextChanging += (_, _) => Filter();
        Commands.SelectionChanged += (_, _) => UpdateActions();
        SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Height < 190;
            Surface.Margin = compact ? new Thickness(3) : new Thickness(8, 14, 8, 6);
            Hints.Visibility = args.NewSize.Width < 440 ? Visibility.Collapsed : Visibility.Visible;
        };
        Surface.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Height < 160 && Editing;
            PanelLayout.Padding = compact ? new Thickness(7, 1, 7, 1) : new Thickness(7, 6, 7, 6);
            PanelLayout.RowSpacing = compact ? 2 : 8;
            EditorLayout.RowSpacing = compact ? 4 : 12;
        };
        Loaded += (_, _) => FocusInput();
    }

    internal async Task OpenAsync()
    {
        if (!Editing) Search.Text = "";
        FocusInput();
        if (!Editing) await RefreshAsync();
    }

    internal void FocusInput()
    {
        if (!IsLoaded || !_tab.CanUsePalette(_session)) return;
        if (Editing) (_original is null ? CommandName : CommandText).Focus(FocusState.Programmatic);
        else
        {
            Search.Focus(FocusState.Programmatic);
            Search.SelectAll();
        }
    }

    internal void Dismiss()
    {
        _menu?.Hide();
        _composing = false;
        Visibility = Visibility.Collapsed;
    }

    private void HideClick(object sender, RoutedEventArgs e) => _tab.HideCommands();

    private void OutsidePressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        _tab.HideCommands();
    }

    internal void RememberFocus(Control? source)
    {
        _returnFocus = source == Search || source == CommandName || source == CommandText ? source : null;
    }

    internal void RestoreFocus()
    {
        // Only text fields are stable across recycling. A button or result may
        // have moved while hidden. Never send those keystrokes to the shell.
        if (_returnFocus?.Focus(FocusState.Programmatic) != true) FocusInput();
    }

    private void PaletteKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || _composing || _menu?.IsOpen == true || !_tab.CanUsePalette(_session)) return;
        if (AppShortcuts.Matches(AppShortcutAction.SearchCancel, e.Key))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) _tab.HideCommands();
            return;
        }
        if (Editing) return;
        if (AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key))
        {
            e.Handled = true;
            FocusInput();
            return;
        }

        // Do not turn Enter on a toolbar, favorite or context-menu button into a send.
        var inSearch = Search.FocusState != FocusState.Unfocused;
        if (!inSearch && e.OriginalSource is not (ListView or ListViewItem)) return;
        var previous = AppShortcuts.Matches(AppShortcutAction.HistoryPrevious, e.Key);
        if (inSearch && (previous || AppShortcuts.Matches(AppShortcutAction.HistoryNext, e.Key)))
        {
            e.Handled = true;
            if (Commands.Items.Count == 0 || _busy) return;
            Commands.SelectedIndex = Math.Clamp(Commands.SelectedIndex + (previous ? -1 : 1), 0, Commands.Items.Count - 1);
            Commands.ScrollIntoView(Commands.SelectedItem);
        }
        else if (AppShortcuts.Matches(AppShortcutAction.ListActivate, e.Key))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown && Commands.SelectedItem is SshCommand command)
                Run(command, keepOpen: AppShortcuts.Matches(AppShortcutAction.SearchSubmitPrevious, e.Key));
        }
    }

    private void Filter(SshCommand? select = null)
    {
        var term = Search.Text.Trim();
        var matches = term.Length == 0 ? _items : _items.Where(item =>
            item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            item.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        Commands.ItemsSource = matches;
        Commands.SelectedItem = matches.FirstOrDefault(c => c == select) ?? matches.FirstOrDefault();
        if (Commands.SelectedItem is { } selected) Commands.ScrollIntoView(selected);
        _lastSent = null;
        Summary.Text = term.Length == 0 ? $"Commands · {_items.Count}" : $"{matches.Count} / {_items.Count}";
        Empty.Visibility = matches.Count == 0 && _loadError is null ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _items.Count == 0
            ? UiText.Get("SshCommandEmpty", "Select + to save a command for this login.")
            : UiText.Get("SshCommandNoMatches", "No matching commands.");
        Message(_loadError ?? "");
        UpdateActions();
    }

    private void UpdateActions() => CommandActions.IsEnabled = !_busy && Commands.SelectedItem is SshCommand;

    private void Message(string text)
    {
        Notice.Text = text;
        Notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Footer.Visibility = text.Length == 0 && !Editing ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool Current(SshCommand command) => !_busy && !Editing && !_token.IsCancellationRequested &&
        _tab.CanUsePalette(_session) && Commands.Items.Contains(command);

    private SshCommand? CurrentRow(DependencyObject? source)
    {
        // A recycled or outgoing row must never run a command from the previous search.
        for (var node = source; node is not null && node != Commands; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ListViewItem { IsLoaded: true, Content: SshCommand command } row) continue;
            var index = Commands.IndexFromContainer(row);
            return index >= 0 && index < Commands.Items.Count && ReferenceEquals(Commands.Items[index], command) &&
                Current(command) ? command : null;
        }
        return null;
    }

    private void CommandActionChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Button button || args.NewValue is not SshCommand command) return;
        if (button.Name == "RunCommand")
        {
            SshUi.LabelIcon(button, $"{UiText.Get("SshCommandRun", "Run")} · {command.Text}");
            return;
        }
        if (button.Content is FontIcon star)
        {
            star.Glyph = command.Favorite ? "\uE735" : "\uE734";
            star.Opacity = command.Favorite ? 1 : .55;
        }
        var label = command.Favorite ? UiText.Get("SshCommandUnstar", "Remove from favorites") :
            UiText.Get("SshCommandStar", "Add to favorites");
        SshUi.LabelIcon(button, $"{label} · {command.Name}");
    }

    private async void FavoriteClick(object sender, RoutedEventArgs e)
    {
        if (CurrentRow(sender as DependencyObject) is not { } command) return;
        await RefreshAsync(command, command with { Favorite = !command.Favorite });
    }

    private void RunClick(object sender, RoutedEventArgs e)
    {
        if (CurrentRow(sender as DependencyObject) is { } command) Run(command, keepOpen: true);
    }

    private void Run(SshCommand command, bool keepOpen)
    {
        if (!Current(command)) return;
        if (!_tab.SendCommand(_session, command.Text))
        {
            Message(UiText.Get("SshSendFailed", "Could not queue the command."));
            return;
        }
        if (!keepOpen)
        {
            _tab.HideCommands();
            return;
        }
        Commands.SelectedItem = command;
        _repeats = command == _lastSent ? _repeats + 1 : 1;
        _lastSent = command;
        Message("");
        Summary.Text = UiText.Format("SshCommandRepeat", "Sent ×{0} · {1}", _repeats, command.Name);
        Search.Focus(FocusState.Programmatic);
    }

    private void AddClick(object sender, RoutedEventArgs e) => Edit(null);

    private void Edit(SshCommand? command)
    {
        _original = command;
        CommandName.Text = command?.Name ?? "";
        CommandText.Text = command?.Text ?? "";
        Heading.Text = command is null ? "New Command" : "Edit Command";
        AutomationProperties.SetName(Heading, command is null ? UiText.Get("SshCommandNew", "Add command") :
            UiText.Get("SshCommandEditor", "Edit command"));
        SearchRow.Visibility = CommandActions.Visibility = AddCommand.Visibility = Browse.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        DeleteCommand.Visibility = command is null ? Visibility.Collapsed : Visibility.Visible;
        Editor.Visibility = Visibility.Visible;
        Message("");
        UpdateDraft();
        (command is null ? CommandName : CommandText).Focus(FocusState.Programmatic);
    }

    private SshCommand Draft => new(CommandName.Text.Trim(), CommandText.Text)
    {
        Favorite = _original is { Favorite: true } && CommandName.Text.Trim() == _original.Name
    };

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
        Heading.Visibility = Editor.Visibility = Visibility.Collapsed;
        SearchRow.Visibility = CommandActions.Visibility = AddCommand.Visibility = Browse.Visibility = Visibility.Visible;
        Message(_loadError ?? "");
        FocusInput();
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        var command = Draft;
        if (command.IsValid()) await RefreshAsync(command.Name == _original?.Name ? _original : null, command);
    }

    private async Task RefreshAsync(SshCommand? expected = null, SshCommand? replacement = null)
    {
        if (_busy || _token.IsCancellationRequested) return;
        _busy = true;
        AddCommand.IsEnabled = Editor.IsEnabled = Commands.IsEnabled = false;
        UpdateActions();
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
            _loadError = null;
            _items = items;
            if (changing && ok && Editing)
            {
                ShowList();
                if (replacement is not null) Search.Text = "";
            }
            Filter(ok ? replacement : null);
            if (!ok)
            {
                if (Editing) UpdateDraft();
                Message(UiText.Get("SshCommandConflict", "The saved command changed. Cancel and reopen it, or save a copy."));
            }
            else if (changing && !Editing && _tab.CanUsePalette(_session)) Search.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // A write may already have committed before a subsequent read failed.
            // Do not let Enter run stale data. Keep an unfinished editor intact.
            _items = [];
            _loadError = ex.Message;
            Filter();
        }
        finally
        {
            _busy = false;
            AddCommand.IsEnabled = _loadError is null;
            Editor.IsEnabled = Commands.IsEnabled = true;
            UpdateActions();
        }
    }
}

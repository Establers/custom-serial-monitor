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
    private IReadOnlyList<SshCommand> _items = [];
    private SshCommand? _original;
    private SshCommand? _lastSent;
    private int _repeats;
    private bool _busy, _composing, _hadPanelFocus;
    private string? _loadError;
    private Control? _returnFocus;
    private MenuFlyout? _menu;
    private bool Editing => Editor.Visibility == Visibility.Visible;

    internal SshCommandPanel(SshTab tab, SshProfileStore store, SshSession session, CancellationToken token)
    {
        (_tab, _store, _session, _token) = (tab, store, session, token);
        InitializeComponent();
        Resizer = new(this, "SshCommandResize", UiText.Get("SshCommandResize", "Resize quick commands. Double-click to reset."));
        // The grip is a sibling, so its keyboard events don't bubble through this control.
        ResizeHandle.PreviewKeyDown += PanelKeyDown;
        AutomationProperties.SetName(this, UiText.Get("SshCommands", "Quick commands"));
        SshUi.LabelIcon(AddCommand, UiText.Get("SshCommandNew", "Add command"));
        SshUi.LabelIcon(HideCommands, UiText.Get("SshCommandHide", "Close quick commands"));
        SshUi.LabelIcon(CommandActions, UiText.Get("SshCommandActions", "Manage selected command"));
        SshUi.LabelIcon(DeleteCommand, UiText.Get("SshCommandDelete", "Delete command"));
        AutomationProperties.SetName(Search, UiText.Get("SshCommandSearch", "Search by name or command"));
        var keys = UiText.Get("HelpKeySshQuickCommands", "Enter runs and closes. Shift+Enter keeps the panel open. Esc closes.");
        AutomationProperties.SetHelpText(Search, keys);
        AppToolTipService.SetToolTip(Search, keys);
        AutomationProperties.SetName(Commands, UiText.Get("SshSavedCommands", "Saved commands"));
        SshUi.LabelField(CommandName, CommandNameLabel, UiText.Get("DialogName", "Name"));
        SshUi.LabelField(CommandText, CommandTextLabel, UiText.Get("SshCommandLine", "Command"));
        Duplicate.Text = UiText.Get("SshCommandDuplicate", "This name is already in use.");
        SshUi.LabelIcon(CancelEdit, UiText.Get("DialogCancel", "Cancel"));
        CommandName.TextChanged += (_, _) => UpdateDraft();
        CommandText.TextChanged += (_, _) => UpdateDraft();
        foreach (var field in new[] { Search, CommandName, CommandText })
        {
            field.TextCompositionStarted += (_, _) => _composing = true;
            field.TextCompositionEnded += (_, _) => _composing = false;
            field.LostFocus += (_, _) => _composing = false;
        }
        // Update synchronously so Enter can never execute a result from the previous query.
        Search.TextChanging += (_, _) => Filter();
        Commands.SelectionChanged += (_, _) =>
        {
            Summary.Visibility = Visibility.Collapsed;
            UpdateActions();
        };
        Surface.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Height < 150;
            PanelLayout.Padding = compact ? new Thickness(4, 1, 4, 1) : new Thickness(4);
            PanelLayout.RowSpacing = compact ? 2 : 4;
            EditorLayout.RowSpacing = compact ? 4 : 12;
        };
        Loaded += FirstLoad;
    }

    private void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        FocusInput();
    }

    internal async Task OpenAsync()
    {
        if (!Editing)
        {
            Search.Text = "";
            Commands.SelectedItem = null;
        }
        FocusInput();
        if (!Editing) await RefreshAsync();
    }

    internal void FocusInput()
    {
        if (!IsLoaded || !_tab.CanUseCommands(_session)) return;
        var field = !Editing ? Search : _original is null ? CommandName : CommandText;
        // A save temporarily disables the editor. An explicit request to focus
        // quick commands must still move keyboard input away from the shell.
        if (!field.IsEnabled || !field.Focus(FocusState.Programmatic))
            HideCommands.Focus(FocusState.Programmatic);
        else if (field == Search) Search.SelectAll();
    }

    internal void Dismiss()
    {
        _menu?.Hide();
        _composing = false;
        Resizer.SetVisible(false);
    }

    private void HideClick(object sender, RoutedEventArgs e) => _tab.HideCommands();

    internal void RememberFocus(DependencyObject? source)
    {
        // Never retain a recycled ListViewItem. Only the panel's own text
        // fields can restore the exact caret and selection.
        _returnFocus = source == Search || source == CommandName || source == CommandText ? (Control)source : null;
        _hadPanelFocus = false;
        for (var node = source; node is not null && node != _tab; node = VisualTreeHelper.GetParent(node))
        {
            if (node != this && node != ResizeHandle) continue;
            _hadPanelFocus = true;
            break;
        }
    }

    internal bool RestoreFocus()
    {
        if (!_hadPanelFocus) return false;
        if (_returnFocus?.Focus(FocusState.Programmatic) != true) FocusInput();
        return true;
    }

    private void PanelKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || _composing || _menu?.IsOpen == true || !_tab.CanUseCommands(_session)) return;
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

    private void Filter(string? selectedName = null)
    {
        var term = Search.Text.Trim();
        var matches = term.Length == 0 ? _items : _items.Where(item =>
            item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            item.Text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        Commands.ItemsSource = matches;
        // A new query starts at the top. A refresh restores the same command
        // from disk or leaves no selection if another tab removed it.
        Commands.SelectedItem = selectedName is null ? matches.FirstOrDefault() :
            matches.FirstOrDefault(item => item.Name == selectedName);
        if (Commands.SelectedItem is { } selected) Commands.ScrollIntoView(selected);
        _lastSent = null;
        Search.PlaceholderText = $"Search commands  ·  {_items.Count}";
        Summary.Visibility = Visibility.Collapsed;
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
        if (text.Length > 0) Summary.Visibility = Visibility.Collapsed;
    }

    private void Feedback(string text, string description)
    {
        Summary.Text = text;
        AutomationProperties.SetName(Summary, description);
        AppToolTipService.SetToolTip(Summary, description);
        Summary.Visibility = Visibility.Visible;
    }

    private bool Current(SshCommand command) => !_busy && !Editing && !_token.IsCancellationRequested &&
        _tab.CanUseCommands(_session) && Commands.Items.Contains(command);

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
        Feedback($"×{_repeats}", UiText.Format("SshCommandRepeat", "Sent ×{0} · {1}", _repeats, command.Name));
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

    private async void CancelClick(object sender, RoutedEventArgs e)
    {
        ShowList();
        FocusInput();
        // A draft can outlive edits from another tab for this login. Gate
        // execution immediately until the current command list is available.
        await RefreshAsync();
    }

    private void ShowList()
    {
        _original = null;
        CommandName.Text = CommandText.Text = "";
        Heading.Visibility = Editor.Visibility = Visibility.Collapsed;
        SearchRow.Visibility = CommandActions.Visibility = AddCommand.Visibility = Browse.Visibility = Visibility.Visible;
        Message(_loadError ?? "");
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
            // A save may finish after the user has gone back to typing in the console.
            var restoreSearch = changing && _hadPanelFocus;
            var selectedName = changing ? (replacement ?? expected)?.Name :
                (Commands.SelectedItem as SshCommand)?.Name;
            if (changing && ok && Editing)
            {
                ShowList();
                if (replacement is not null) Search.Text = "";
            }
            Filter(selectedName);
            if (!ok)
            {
                if (Editing) UpdateDraft();
                Message(UiText.Get("SshCommandConflict", "The saved command changed. Cancel and reopen it, or save a copy."));
            }
            else if (restoreSearch && !Editing && _tab.CanUseCommands(_session)) Search.Focus(FocusState.Programmatic);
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

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _commands = SshUi.Button("", "SshCommands");
    private SshCommandPanel? _commandPanel;
    private bool CommandsOpen => _commandPanel?.Visibility == Visibility.Visible;
    private bool _restoreFiles;

    private bool CanSendInput(SshSession session) =>
        !_closed && !_changingProfile && !HasDialog && _terminal.Active &&
        _connection is { IsCancellationRequested: false } && _session == session && session.AcceptingInput &&
        Profile.Address == session.Profile.Address;

    private void UpdateCommandTool()
    {
        var label = CommandsOpen ? UiText.Get("SshCommandHide", "Close quick commands") :
            UiText.Get("SshCommands", "Quick commands");
        SshTool.Set(_commands, SshTool.Commands, label, active: CommandsOpen);
        if (!CommandsOpen)
            AppToolTipService.SetToolTip(_commands, label + "  " +
                AppShortcuts.Catalog.Gestures(AppShortcutAction.SshQuickCommands)[0]);
    }

    private void CommandKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || !AppShortcuts.Matches(AppShortcutAction.SshQuickCommands, e.Key)) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) _ = OpenCommandsAsync();
    }

    private async Task OpenCommandsAsync()
    {
        if (_session is not { } session || !CanSendInput(session)) return;
        try
        {
            if (CommandsOpen)
            {
                _commandPanel!.FocusInput();
                return;
            }

            if (_commandPanel is null)
            {
                _commandPanel = new(this, _store, session, _connection!.Token);
                _body.Children.Add(_commandPanel);
                _body.Children.Add(_commandPanel.ResizeHandle);
                ArrangePanels();
            }
            // Borrow the dock, not the SFTP session. Keep its listing,
            // selection, size and any ongoing transfer intact.
            _restoreFiles = _browser?.Panel.Visibility == Visibility.Visible;
            if (_restoreFiles) SetFilesVisible(false);
            _commandPanel.Resizer.SetVisible(true);
            UpdateCommandTool();
            await _commandPanel.OpenAsync();
        }
        catch (Exception ex) { if (!_closed && _session == session) ReportError(ex.Message); }
    }

    internal void HideCommands(bool focusConsole = true)
    {
        if (!CommandsOpen) return;
        _commandPanel!.Dismiss();
        if (_restoreFiles && CanBrowseFiles) SetFilesVisible(true);
        _restoreFiles = false;
        UpdateCommandTool();
        if (focusConsole) _terminal.FocusConsole();
    }

    internal bool CanUseCommands(SshSession session) => CanSendInput(session) && CommandsOpen;

    internal bool SendCommand(SshSession session, string text) =>
        CanUseCommands(session) && SshCommand.IsValidText(text) && session.TrySend(text + "\r");

    private sealed class TerminalSession(SshTab tab, SshSession session) : ITerminalSession
    {
        public bool AcceptingInput => session.AcceptingInput;
        public Task ShellEnded => session.ShellEnded;
        public bool TrySend(string data) => session.TrySend(data);
        public bool TryPaste(string data) => !tab.CanSendInput(session) || session.TryPaste(data);
        public bool Resize(int columns, int rows) => session.Resize(columns, rows);
    }
}

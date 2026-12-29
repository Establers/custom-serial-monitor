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
    private bool PaletteOpen => _commandPanel?.Visibility == Visibility.Visible;

    private bool CanSendInput(SshSession session) =>
        !_closed && !_changingProfile && !HasDialog && _terminal.Active &&
        _connection is { IsCancellationRequested: false } && _session == session && Profile.Address == session.Profile.Address;

    private void UpdateCommandTool()
    {
        var label = PaletteOpen ? UiText.Get("SshCommandHide", "Close quick commands") :
            UiText.Get("SshCommands", "Quick commands");
        SshTool.Set(_commands, SshTool.Commands, label, active: PaletteOpen);
        if (!PaletteOpen)
            AppToolTipService.SetToolTip(_commands, label + "  " +
                AppShortcuts.Catalog.Gestures(AppShortcutAction.SshCommandPalette)[0]);
    }

    private void CommandKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || !AppShortcuts.Matches(AppShortcutAction.SshCommandPalette, e.Key)) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) _ = OpenCommandsAsync();
    }

    private async Task OpenCommandsAsync()
    {
        if (_session is not { } session || !CanSendInput(session)) return;
        try
        {
            if (PaletteOpen)
            {
                _commandPanel!.FocusInput();
                return;
            }

            if (_commandPanel is null)
            {
                _commandPanel = new(this, _store, session, _connection!.Token);
                // Overlay the body in the same star-sized cell. The SFTP dock,
                // its transfer footer and the shell's PTY grid remain untouched.
                Grid.SetRow(_commandPanel, 1);
                _layout.Children.Add(_commandPanel);
            }
            _commandPanel.Visibility = Visibility.Visible;
            UpdateCommandTool();
            await _commandPanel.OpenAsync();
        }
        catch (Exception ex) { if (!_closed && _session == session) ReportError(ex.Message); }
    }

    internal void HideCommands(bool focusConsole = true)
    {
        if (!PaletteOpen) return;
        _commandPanel!.Dismiss();
        UpdateCommandTool();
        if (focusConsole) _terminal.FocusConsole();
    }

    internal bool CanUsePalette(SshSession session) => CanSendInput(session) && PaletteOpen;

    internal bool SendCommand(SshSession session, string text) =>
        CanUsePalette(session) && SshCommand.IsValidText(text) && session.TrySend(text + "\r");

    private void Paste(SshSession session, string data)
    {
        if (!CanSendInput(session) || data.Length == 0) return;
        if (!session.TryPaste(data))
            ReportError(UiText.Get("SshPasteBusy", "Paste skipped. Wait for the previous input to finish."));
    }
}

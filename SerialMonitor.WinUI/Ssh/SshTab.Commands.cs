using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _commands = SshUi.Button(UiText.Get("SshCommands", "Quick commands"), "SshCommands");
    private SshCommandPanel? _commandPanel;

    private bool CanSendInput(SshSession session) =>
        !_closed && !_changingProfile && !HasDialog && _terminal.Active &&
        _connection is { IsCancellationRequested: false } && _session == session && Profile.Address == session.Profile.Address;

    private async Task ToggleCommandsAsync()
    {
        if (_session is not { } session || !CanSendInput(session)) return;
        if (_commandPanel?.Visibility == Visibility.Visible)
        {
            HideCommands();
            return;
        }

        // Files and commands share one panel slot. The transfer footer stays in its own row.
        _browser?.Resizer.SetVisible(false);
        if (_commandPanel is null)
        {
            _commandPanel = new(this, _store, session, _connection!.Token);
            _body.Children.Add(_commandPanel);
            _body.Children.Add(_commandPanel.ResizeHandle);
            ArrangePanels();
        }
        await _commandPanel.OpenAsync();
    }

    internal void HideCommands()
    {
        if (_commandPanel is null) return;
        _commandPanel.Resizer.SetVisible(false);
        _terminal.FocusConsole();
    }

    internal bool SendCommand(SshSession session, string text)
    {
        if (!CanSendInput(session) || _commandPanel?.Visibility != Visibility.Visible ||
            !SshCommand.IsValidText(text) || !session.TrySend(text + "\r")) return false;

        _terminal.View.Focus(FocusState.Programmatic);
        return true;
    }

    private void Paste(SshSession session, string data)
    {
        if (!CanSendInput(session) || data.Length == 0) return;
        if (!session.TryPaste(data))
            ReportError(UiText.Get("SshPasteBusy", "Paste skipped. Wait for the previous input to finish."));
    }
}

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

        // Files and commands share the side column. The transfer footer stays in its own row.
        if (_browser?.Panel.Visibility == Visibility.Visible) _browser.Toggle();
        if (_commandPanel is null)
        {
            _commandPanel = new(this, _store, session, _connection!.Token);
            Grid.SetRow(_commandPanel, 1);
            Grid.SetColumn(_commandPanel, 1);
            _layout.Children.Add(_commandPanel);
        }
        await _commandPanel.OpenAsync();
    }

    internal void HideCommands()
    {
        if (_commandPanel is null) return;
        _commandPanel.Visibility = Visibility.Collapsed;
        _terminal.View.Focus(FocusState.Programmatic);
    }

    internal bool SendCommand(SshSession session, string text)
    {
        if (!CanSendInput(session) || _commandPanel?.Visibility != Visibility.Visible ||
            !SshCommand.IsValidText(text) || !session.TrySend(text + "\r")) return false;

        _terminal.View.Focus(FocusState.Programmatic);
        return true;
    }

    private async Task PasteAsync(SshSession session, string data)
    {
        if (!CanSendInput(session) || data.Length == 0) return;
        try
        {
            var length = SshSession.PasteLength(data);
            var multiline = data.AsSpan().ContainsAny('\r', '\n');
            if (multiline || length > 5 * 1024)
            {
                var message = UiText.Format("SshPasteTarget", "Send {1:N0} characters to {0}?", Profile.DisplayAddress(), length)
                    + "\n\n" + (multiline
                        ? UiText.Get("SshPasteLines", "Line breaks may run commands immediately.")
                        : UiText.Get("SshPasteLarge", "The remote terminal may take time to process this text."));
                var dialog = SshUi.Dialog(this, UiText.Get("SshPasteTitle", "Paste into SSH"),
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    UiText.Get("SshPaste", "Paste"));
                var result = await ShowDialogAsync(dialog);
                // The original connection may have ended while the prompt was open.
                if (!CanSendInput(session)) return;
                _terminal.View.Focus(FocusState.Programmatic);
                if (result != ContentDialogResult.Primary) return;
            }
            if (!session.TryPaste(data))
                ReportError(UiText.Get("SshPasteBusy", "Paste skipped. Wait for the previous input to finish."));
        }
        catch (Exception ex)
        {
            if (!_closed && _session == session) ReportError(ex.Message);
        }
    }
}

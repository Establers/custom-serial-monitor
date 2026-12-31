using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab
{
    private readonly Button _access = SshUi.Button("", "TerminalAccess");
    private LocalTerminalSession? _live;
    private TerminalGrant? _grant;
    private AutomationPipeHost? _pipe;
    private bool _granting;
    private Task _withdrawn = Task.CompletedTask;

    private Button ControlButton()
    {
        var menu = new MenuFlyout();
        _access.Flyout = menu;
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            if (_grant is not null)
            {
                var off = new MenuFlyoutItem { Name = "TerminalRevoke", Text = UiText.Get("TerminalRevoke", "Stop sharing") };
                off.Click += (_, _) => Revoke();
                menu.Items.Add(off);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            var policy = _host.TerminalPolicy;
            if (!policy.Ready || policy.Permissions.Scope == AutomationScope.Blocked)
            {
                menu.Items.Add(new MenuFlyoutItem { IsEnabled = false, Text = UiText.Get("TerminalAccessBlocked", "Check Plugin permissions") });
                return;
            }
            Add(false, "TerminalAllowRead", UiText.Get("TerminalAllowRead", "Allow screen reading"));
            Add(true, "TerminalAllowInput", UiText.Get("TerminalAllowInput", "Allow screen reading and input"));
            void Add(bool input, string id, string label)
            {
                var item = new MenuFlyoutItem { Name = id, Text = label,
                    IsEnabled = _grant?.AllowsInput != input && (!input || policy.Permissions.Scope == AutomationScope.Full) };
                if (input && policy.Permissions.Scope != AutomationScope.Full)
                    item.Text += " · " + UiText.Get("TerminalAccessFull", "Full control required in Plugin");
                item.Click += async (_, _) => await AllowAsync(input);
                menu.Items.Add(item);
            }
        };
        return _access;
    }

    private void UpdateAccess()
    {
        if (_closed) return;
        var label = _grant is null ? UiText.Get("TerminalAccess", "AI access") :
            _grant.AllowsInput ? UiText.Get("TerminalAccessWrite", "AI input") : UiText.Get("TerminalAccessRead", "AI read");
        SshTool.Set(_access, SshTool.Share, _grant is null ? label :
            $"{label} · {UiText.Get("TerminalRevoke", "Stop sharing")}", label, active: _grant is not null);
        _access.IsEnabled = !_granting && _live is { AcceptingInput: true };
    }

    private async Task AllowAsync(bool input)
    {
        if (_closed || _granting || HasDialog || !_terminal.Active || _live is not { AcceptingInput: true } session) return;
        var policy = _host.TerminalPolicy;
        var required = input ? AutomationScope.Full : AutomationScope.ReadOnly;
        if (!policy.Ready || policy.Permissions.Scope < required) return;
        _granting = true;
        try
        {
            Revoke();
            var title = input ? UiText.Get("TerminalConfirmInput", "Allow AI to read and type here?") :
                UiText.Get("TerminalConfirmRead", "Allow AI to read this terminal?");
            var target = TabLabel == Profile.Shell.Name ? TabLabel : $"{TabLabel} · {Profile.Shell.Name}";
            var message = target + "\n\n" + UiText.Get("TerminalShareWarning",
                "Local tools running as this Windows user can read the live screen, including sensitive text. Access ends when this terminal stops.");
            if (input) message += "\n\n" + UiText.Get("TerminalInputWarning",
                "Input can execute commands. After a CLI exits, input can reach the command prompt. Stop sharing before entering secrets.");
            var dialog = SshUi.Dialog(this, title, message, UiText.Get("TerminalGrant", "Allow for this session"));
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || _closed || _live != session ||
                !_terminal.Active || !policy.Ready || policy.Permissions.Scope < required || !session.AcceptingInput) return;

            var surface = _terminal;
            var grant = new TerminalGrant(session, policy.Permissions, input, TabLabel, Profile.Shell.Name,
                token => surface.ReadScreenAsync(session, token));
            _grant = grant;
            policy.Restricted += Revoke;
            var queue = _host.DispatcherQueue;
            var pipe = await Task.Run(() => new AutomationPipeHost(grant.Id, grant.HandleAsync, ex =>
            {
                RuntimeDiagnostics.RecordError("Terminal.Pipe", ex);
                queue.TryEnqueue(() =>
                {
                    if (_grant != grant) return;
                    Revoke();
                    ReportError(UiText.Get("TerminalShareFailed", "Terminal sharing stopped. Try again."));
                });
            }, RuntimeInstanceStorage.Current.TerminalInstancesDirectory));
            if (_grant != grant || !grant.Available || _closed)
            {
                await Task.Run(async () => await pipe.DisposeAsync());
                return;
            }
            _pipe = pipe;
            pipe.Start();
            _terminal.FocusConsole();
        }
        catch (Exception ex)
        {
            Revoke();
            ReportError(ex.Message);
        }
        finally
        {
            _granting = false;
            UpdateAccess();
        }
    }

    private void Revoke()
    {
        _host.TerminalPolicy.Restricted -= Revoke;
        _grant?.Revoke();
        _grant = null;
        if (_pipe is { } pipe)
        {
            _pipe = null;
            _withdrawn = Task.Run(async () =>
            {
                try { await pipe.DisposeAsync(); }
                catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.Withdraw", ex); }
            });
        }
        UpdateAccess();
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab
{
    private const string Shield = "M8 1.5 L14 3.8 V7 C14 10.5 11.5 13.1 8 14.5 C4.5 13.1 2 10.5 2 7 V3.8 Z";
    private readonly Button _access = SshUi.Button("", "TerminalAccess");
    private LocalTerminalSession? _live;
    private TerminalEndpoint? _local, _remote;
    private Task _withdrawn = Task.CompletedTask;
    private TerminalAccessSettings Access => _host.TerminalAccess;
    private readonly Flyout _flyout = new() { FlyoutPresenterStyle = SshUi.Style("CompactCardFlyoutPresenterStyle") };
    private bool _showingSsh;

    private Button ControlButton()
    {
        Access.Changed += AccessChanged;
        _access.Flyout = _flyout;
        _flyout.Opening += (_, _) =>
        {
            _showingSsh = false;
            _flyout.Content = PermissionPanel();
        };
        _flyout.Closed += (_, _) => { _showingSsh = false; _flyout.Content = null; };
        return _access;
    }

    private void UpdateAccess()
    {
        if (_closed) return;
        var label = Access.Mode is { } mode ? PermissionName(mode) : UiText.Get("TerminalAccess", "Plugin");
        if (Access.SaveFailed) label = UiText.Get("TerminalSaveFailed", "Save failed");
        if (_remote is not null) label += " · SSH";
        if (_approval is not null) label = UiText.Get("TerminalPending", "Request pending");
        var tip = UiText.Get("TerminalAccessTitle", "Plugin permissions") + " · " + label;
        if (_remote?.Remote is { } remote) tip += "\n" + remote.Address;
        SshTool.Set(_access, Shield, tip, label, active: Access.Mode is not null);
        _access.IsEnabled = Access.Loaded.IsCompleted && _host.TerminalPolicy.Ready;
    }

    private void AccessChanged()
    {
        if (_closed) return;
        Revoke();
        if (Access.Mode is { } mode && Access.Permitted(mode) && _live is { AcceptingInput: true } session)
            _local = CreateEndpoint(session, mode, null);
        UpdateAccess();
        if (_flyout.IsOpen) _flyout.Hide();
    }

    private TerminalEndpoint CreateEndpoint(LocalTerminalSession session, TerminalPermission mode, TerminalDestination? remote)
    {
        var surface = _terminal;
        var dispatcher = _host.DispatcherQueue;
        var grant = new TerminalGrant(session, _host.TerminalPolicy.Permissions, mode, TabLabel, Profile.Shell.Name,
            token => surface.ReadScreenAsync(session, token),
            (request, token) => AskAsync(dispatcher, session, remote, request, token),
            () => remote?.Active ?? true, permissionCurrent: Access.CaptureValidation());
        return new(grant, remote, (endpoint, error) => dispatcher.TryEnqueue(() =>
        {
            if (_closed || endpoint != _local && endpoint != _remote) return;
            if (!endpoint.Ready)
            {
                if (endpoint == _local) _local = null;
                else _remote = null;
                if (error is not null)
                {
                    RuntimeDiagnostics.RecordError("Terminal.Share", error);
                    ReportError(endpoint.Remote is null ? UiText.Get("TerminalShareFailed", "Terminal sharing stopped. Try again.") :
                        error is SerialAgentException { Error: SerialAgentError.Busy }
                            ? UiText.Get("TerminalSshBusy", "This account is already sharing a terminal.")
                            : SshUi.AgentError(error));
                }
            }
            UpdateAccess();
            if (_flyout.IsOpen && _showingSsh) _flyout.Content = SshPanel();
        }));
    }

    private void ShareWith(TerminalDestination destination, TerminalPermission mode)
    {
        if (_closed || !_terminal.Active || _remote is not null || !destination.Active || _live is not { AcceptingInput: true } session ||
            mode != Access.Mode || !Access.Permitted(mode) || !_host.TerminalDestinations().Contains(destination))
        {
            _flyout.Hide();
            return;
        }
        _remote = CreateEndpoint(session, mode, destination);
        UpdateAccess();
        _flyout.Content = SshPanel();
    }

    private void StopEndpoint(ref TerminalEndpoint? endpoint)
    {
        if (endpoint is not { } old) return;
        endpoint = null;
        old.Stop();
        _withdrawn = _withdrawn.IsCompleted ? old.Completion : Task.WhenAll(_withdrawn, old.Completion);
    }

    private void Revoke()
    {
        CancelApproval();
        StopEndpoint(ref _remote);
        StopEndpoint(ref _local);
        UpdateAccess();
    }

    private void PolicyStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_host.TerminalPolicy.Ready)) UpdateAccess();
    }

    private async Task RefreshAccessAfterLoadAsync()
    {
        await Access.Loaded;
        UpdateAccess();
    }
}

using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    internal TerminalDestination? TerminalDestination =>
        CanBrowseFiles && _connection is { IsCancellationRequested: false } connection
            ? new(_session.Profile.DisplayAddress(), _session, connection.Token) : null;
}

internal sealed partial class SerialTabWindow
{
    internal TerminalDestination[] TerminalDestinations() =>
        _items.Keys.OfType<SshTab>().Select(t => t.TerminalDestination).OfType<TerminalDestination>().ToArray();
}

internal sealed record TerminalDestination(string Address, SshSession Session, CancellationToken Connection)
{
    internal bool Active => !Connection.IsCancellationRequested && !Session.ShellEnded.IsCompleted;
    public override string ToString() => Address;
}

// Separate registration for each local grant and each explicitly selected SSH connection.
// The serial relay can neither discover nor control these endpoints.
internal sealed class TerminalEndpoint
{
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _ready;
    private Exception? _failure;
    internal TerminalDestination? Remote { get; }
    internal TerminalGrant Grant { get; }
    internal bool Ready => _ready && Grant.Available;
    internal Task Completion { get; }

    internal TerminalEndpoint(TerminalGrant grant, TerminalDestination? remote, Action<TerminalEndpoint, Exception?> changed)
    {
        Grant = grant;
        Remote = remote;
        Completion = Task.Run(() => RunAsync(changed));
    }

    internal void Stop()
    {
        Grant.Revoke();
        _ = _stop.CancelAsync();
    }

    private async Task RunAsync(Action<TerminalEndpoint, Exception?> changed)
    {
        var storage = RuntimeInstanceStorage.Current;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, Remote?.Connection ?? default);
        var token = lifetime.Token;
        using var revoke = token.Register(Grant.Revoke);
        try
        {
            token.ThrowIfCancellationRequested();
            await using var host = new AutomationPipeHost(Grant.Id, Grant.HandleAsync, ex =>
            {
                _failure = ex;
                Stop();
            }, Remote is null ? storage.TerminalInstancesDirectory : storage.SshTerminalInstancesDirectory);
            host.Start();
            using (var start = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                start.CancelAfter(TimeSpan.FromSeconds(5));
                while (!host.IsListening) await Task.Delay(20, start.Token).ConfigureAwait(false);
            }
            if (Remote is null)
            {
                _ready = true;
                changed(this, null);
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                return;
            }
            if (!Remote.Active || !Grant.Available) return;
            var exe = Path.Combine(AppContext.BaseDirectory, "tools", "serialctl.exe");
            var relay = Remote.Session.ShareSerialAsync(exe, SerialAgentTarget.Terminal(Grant.Id, !Grant.AllowsInput), _ =>
            {
                if (_ready || token.IsCancellationRequested) return;
                _ready = true;
                changed(this, null);
            }, token);
            await Task.WhenAny(relay, Remote.Session.ShellEnded).ConfigureAwait(false);
            Stop();
            await relay.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _failure ??= ex; }
        finally
        {
            Grant.Revoke();
            _ready = false;
            changed(this, _failure);
        }
    }
}

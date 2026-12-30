using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    internal MainViewModel[] AgentTargets() =>
        _items.Keys.OfType<MainWindow>().Select(tab => tab.Model).Where(vm => vm.PluginControl?.Ready == true &&
            !vm.IsShuttingDown && (vm.PluginControl.Access.Scope == AutomationScope.Full ||
            vm.PluginControl.Access.Scope >= AutomationScope.ReadOnly && vm.AutomationState().Connected)).ToArray();
}

internal sealed partial class SshTab
{
    private readonly Button _agent = SshTool.Create("SshAgent", SshTool.Share, UiText.Get("SshAgent", "Share serial"), "Serial");
    private CancellationTokenSource? _sharing;
    private Task _shareWork = Task.CompletedTask;
    private ContentDialog? _agentDialog;
    private SerialAgentTarget? _sharedTarget;
    private SerialAgentState? _agentState;
    private const string Launcher = "python3 -I \"$HOME/.cache/serial-monitor-ssh/client-v2.py\"";

    private static TextBlock AgentNote(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 400, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left
    };

    private async Task ShowAgentAsync()
    {
        if (_closed || HasDialog || _session is not { } session || _connection is not { IsCancellationRequested: false } connection) return;
        try
        {
            if (_sharing is not null)
            {
                if (_agentState is null) await StopAgentAsync();
                else await ShowAgentInstructionsAsync();
                return;
            }

            var targets = _host.AgentTargets().Select(vm => (Model: vm, State: vm.AutomationState())).ToArray();
            var form = new StackPanel { Spacing = 10, MinWidth = 320 };
            form.Children.Add(AgentNote(Profile.DisplayAddress()));
            var selector = MainWindow.TabSelector("SshAgentTarget");
            selector.ItemsSource = targets.Select(t => $"#{t.State.TabNumber}  {t.State.TabName}  ·  " +
                (t.State.Connected ? $"{t.State.Port}  ·  {t.State.BaudRate} bps" : UiText.Get("SshAgentNoPort", "Disconnected"))).ToArray();
            selector.SelectedIndex = targets.Length == 0 ? -1 : 0;
            SerialShareOptions? permissions = null;
            void SelectTarget()
            {
                var index = selector.SelectedIndex;
                permissions!.Select(index >= 0 && targets[index].State.Connected,
                    index >= 0 && targets[index].Model.PluginControl.Access.Scope == AutomationScope.Full);
            }
            if (targets.Length > 0)
            {
                form.Children.Add(MainWindow.ConnectionField(UiText.Get("SshAgentTarget", "Serial tab"), selector));
                permissions = new SerialShareOptions(form, "SshAgentTransmit");
                selector.SelectionChanged += (_, _) => SelectTarget();
                SelectTarget();
                form.Children.Add(AgentNote(UiText.Get("SshAgentConsent",
                    "Creates a Python 3 helper in ~/.cache/serial-monitor-ssh on this server. Share only with a trusted account.")));
            }
            else form.Children.Add(AgentNote(UiText.Get("SshAgentEmpty",
                "Connect a serial tab in this window first. Allow at least read access in Plugin.")));

            var dialog = Dialog(this, UiText.Get("SshAgentTitle", "Share a serial port with Linux"), Scroll(this, form),
                targets.Length > 0 ? UiText.Get("SshAgentStart", "Start sharing") : "");
            if (permissions is not null)
            {
                void Refresh() => dialog.IsPrimaryButtonEnabled = permissions.CanShare;
                permissions.Changed += Refresh;
                Refresh();
            }
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || _closed || session != _session ||
                connection.IsCancellationRequested || selector.SelectedIndex < 0 || _sharing is not null) return;
            var (model, state) = targets[selector.SelectedIndex];
            if (permissions?.CanShare != true) return;
            var target = permissions.Target(state);
            if (!StillShared(model, target))
            {
                ReportError(UiText.Get("SshAgentChanged", "Connection or permissions changed. Select the tab again."));
                return;
            }
            _sharedTarget = target;
            _sharing = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            SshTool.Set(_agent, SshTool.Cancel, UiText.Get("SshAgentCancel", "Cancel sharing"), "Serial", active: true);
            _shareWork = RunAgentAsync(session, model, target, _sharing);
        }
        catch (Exception ex) { ReportAgentError(ex); }
    }

    private bool StillShared(MainViewModel model, SerialAgentTarget target)
    {
        if (!_host.AgentTargets().Contains(model)) return false;
        var state = model.AutomationState();
        if (target.FullControl) return state.InstanceId == target.InstanceId && model.PluginControl.Access.Scope == AutomationScope.Full;
        return state.Connected && state.Port == target.Port && state.SessionGeneration == target.Generation &&
            (target.ReadOnly || model.PluginControl.Access.Scope == AutomationScope.Full);
    }

    private async Task RunAgentAsync(SshSession session, MainViewModel model, SerialAgentTarget target, CancellationTokenSource lifetime)
    {
        var timer = _queue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            if (_sharing != lifetime || lifetime.IsCancellationRequested || StillShared(model, target)) return;
            lifetime.Cancel();
            if (!_closed) ReportError(UiText.Get("SshAgentChanged", "Connection or permissions changed. Select the tab again."));
        };
        try
        {
            timer.Start();
            var path = Path.Combine(AppContext.BaseDirectory, "tools", "serialctl.exe");
            await Task.Run(() => session.ShareSerialAsync(path, target, state =>
                _queue.TryEnqueue(() => AgentStateChanged(lifetime, target, state)), lifetime.Token));
        }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested && !_closed) ReportAgentError(ex); }
        finally
        {
            timer.Stop();
            _agentDialog?.Hide();
            _sharing = null;
            _agentState = null;
            _sharedTarget = null;
            lifetime.Dispose();
            if (!_closed) SshTool.Set(_agent, SshTool.Share, UiText.Get("SshAgent", "Share serial"), "Serial");
        }
    }

    private async void AgentStateChanged(CancellationTokenSource lifetime, SerialAgentTarget target, SerialAgentState state)
    {
        if (_sharing != lifetime || lifetime.IsCancellationRequested || _closed) return;
        try
        {
            var first = _agentState is null;
            _agentState = state;
            var attached = state == SerialAgentState.Attached;
            var name = target.FullControl ? ShareAccess(target) : target.Port;
            var label = attached
                ? UiText.Format("SshAgentAttached", "{0} · Client connected", name)
                : UiText.Format("SshAgentWaiting", "{0} · Sharing", name);
            SshTool.Set(_agent, SshTool.Share, label, $"{name} · {(attached ? "Live" : "Wait")}", active: true);
            if (first && _terminal.Active && !HasDialog) await ShowAgentInstructionsAsync();
        }
        catch (Exception ex) { ReportAgentError(ex); }
    }

    private async Task ShowAgentInstructionsAsync()
    {
        if (_sharedTarget is not { } target || _agentDialog is not null) return;
        var form = new StackPanel { MinWidth = 320, Spacing = 10 };
        var name = target.FullControl ? target.InstanceId : target.Port;
        form.Children.Add(AgentNote($"{Profile.DisplayAddress()}  ·  {name}  ·  {ShareAccess(target)}"));
        form.Children.Add(AgentNote(UiText.Get("SshAgentHint",
            "Copy one command and run it in the Linux terminal. For MCP, restart your agent after registration. Only one client can connect at a time.")));
        var choice = MainWindow.TabSelector("SshAgentClient");
        choice.ItemsSource = new[] { "Codex", "Claude Code", "CLI", "MCP · stdio" };
        choice.SelectedIndex = 0;
        var command = AgentNote("");
        command.Name = "SshAgentCommand";
        command.IsTextSelectionEnabled = true;
        var copy = Button("", "SshAgentCopy");
        void UpdateCommand()
        {
            command.Text = choice.SelectedIndex switch
            {
                0 => $"codex mcp add serial-monitor-ssh -- {Launcher} mcp",
                1 => $"claude mcp add --transport stdio --scope user serial-monitor-ssh -- {Launcher} mcp",
                2 => target.FullControl ? $"{Launcher} status" : $"{Launcher} --target {target.InstanceId}:{target.Generation} status",
                _ => $"{Launcher} mcp"
            };
            copy.Content = UiText.Get("SshAgentCopy", "Copy command");
        }
        choice.SelectionChanged += (_, _) => UpdateCommand();
        UpdateCommand();
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(command.Text);
                Clipboard.SetContent(data);
                copy.Content = UiText.Get("SshAgentCopied", "Copied");
            }
            catch (Exception ex) { ReportAgentError(ex); }
        };
        form.Children.Add(WithActions(choice, copy));
        form.Children.Add(command);
        var dialog = Dialog(this, UiText.Get("SshAgentReady", "Serial sharing is on"), Scroll(this, form),
            UiText.Get("SshAgentStop", "Stop sharing"));
        dialog.CloseButtonText = UiText.Get("SshClose", "Close");
        _agentDialog = dialog;
        try
        {
            if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && _sharedTarget == target)
                await StopAgentAsync();
        }
        finally { _agentDialog = null; }
    }

    private async Task StopAgentAsync()
    {
        if (_sharing is null) return;
        _sharing.Cancel();
        await _shareWork;
    }

    private void ReportAgentError(Exception error)
    {
        RuntimeDiagnostics.RecordError("SSH.SerialAgent", error);
        ReportError(SshUi.AgentError(error));
    }
}

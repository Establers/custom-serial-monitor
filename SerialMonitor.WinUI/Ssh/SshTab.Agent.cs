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
            vm.PluginControl.Access.Scope >= AutomationScope.ReadOnly && vm.AutomationState().Connected).ToArray();
}

internal sealed partial class SshTab
{
    private readonly Button _agent = Button(UiText.Get("SshAgent", "Share serial"), "SshAgent");
    private CancellationTokenSource? _sharing;
    private Task _shareWork = Task.CompletedTask;
    private ContentDialog? _agentDialog;
    private SerialAgentTarget? _sharedTarget;
    private SerialAgentState? _agentState;
    private const string Launcher = "python3 -I \"$HOME/.cache/serial-monitor-ssh/client-v1.py\"";

    private static TextBlock AgentNote(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 400, HorizontalAlignment = HorizontalAlignment.Left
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
            selector.ItemsSource = targets.Select(t =>
                $"#{t.State.TabNumber}  {t.State.TabName}  ·  {t.State.Port}  ·  {t.State.BaudRate} bps").ToArray();
            selector.SelectedIndex = targets.Length == 0 ? -1 : 0;
            var transmit = new CheckBox
            {
                Name = "SshAgentTransmit", Style = Style("CompactCheckBoxStyle"),
                Content = UiText.Get("SshAgentTx", "Allow sending commands and capturing RX")
            };
            var hint = AgentNote("");
            void SelectTarget()
            {
                var index = selector.SelectedIndex;
                transmit.IsChecked = false;
                transmit.IsEnabled = index >= 0 && targets[index].Model.PluginControl.Access.Scope == AutomationScope.Full;
                hint.Text = transmit.IsEnabled
                    ? UiText.Get("SshAgentScope", "The Linux account can read this tab’s status and saved captures.")
                    : UiText.Get("SshAgentLimited", "Status and saved captures only. Sending requires Full control in Plugin.");
            }
            if (targets.Length > 0)
            {
                form.Children.Add(MainWindow.ConnectionField(UiText.Get("SshAgentTarget", "Serial tab"), selector));
                form.Children.Add(transmit);
                form.Children.Add(hint);
                selector.SelectionChanged += (_, _) => SelectTarget();
                SelectTarget();
                form.Children.Add(AgentNote(UiText.Get("SshAgentConsent",
                    "Creates a Python 3 helper in ~/.cache/serial-monitor-ssh on this server. Share only with a trusted account. Disconnecting SSH or the device stops sharing.")));
            }
            else form.Children.Add(AgentNote(UiText.Get("SshAgentEmpty",
                "Connect a serial tab in this window first. Allow at least read access in Plugin.")));

            var dialog = Dialog(this, UiText.Get("SshAgentTitle", "Share a serial tab with Linux"), Scroll(this, form),
                targets.Length > 0 ? UiText.Get("SshAgentStart", "Start sharing") : "");
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || _closed || session != _session ||
                connection.IsCancellationRequested || selector.SelectedIndex < 0 || _sharing is not null) return;
            var (model, state) = targets[selector.SelectedIndex];
            var target = new SerialAgentTarget(state.InstanceId!, state.Port, state.SessionGeneration, transmit.IsChecked != true);
            if (!StillShared(model, target))
            {
                ReportError(UiText.Get("SshAgentChanged", "Connection or permissions changed. Select the tab again."));
                return;
            }
            _sharedTarget = target;
            _sharing = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            _agent.Content = UiText.Get("SshAgentCancel", "Cancel sharing");
            _shareWork = RunAgentAsync(session, model, target, _sharing);
        }
        catch (Exception ex) { ReportAgentError(ex); }
    }

    private bool StillShared(MainViewModel model, SerialAgentTarget target)
    {
        if (!_host.AgentTargets().Contains(model)) return false;
        var state = model.AutomationState();
        return state.Port == target.Port && state.SessionGeneration == target.Generation &&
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
            if (!_closed) _agent.Content = UiText.Get("SshAgent", "Share serial");
        }
    }

    private async void AgentStateChanged(CancellationTokenSource lifetime, SerialAgentTarget target, SerialAgentState state)
    {
        if (_sharing != lifetime || lifetime.IsCancellationRequested || _closed) return;
        try
        {
            var first = _agentState is null;
            _agentState = state;
            _agent.Content = state == SerialAgentState.Attached
                ? UiText.Format("SshAgentAttached", "{0} · Agent connected", target.Port)
                : UiText.Format("SshAgentWaiting", "{0} · Sharing", target.Port);
            if (first && _terminal.Active && !HasDialog) await ShowAgentInstructionsAsync();
        }
        catch (Exception ex) { ReportAgentError(ex); }
    }

    private async Task ShowAgentInstructionsAsync()
    {
        if (_sharedTarget is not { } target || _agentDialog is not null) return;
        var form = new StackPanel { MinWidth = 320, Spacing = 10 };
        form.Children.Add(AgentNote($"{Profile.DisplayAddress()}  ·  {target.Port}  ·  " +
            (target.ReadOnly ? UiText.Get("SshAgentRead", "Read-only") : UiText.Get("SshAgentWrite", "Send and receive"))));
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
                2 => $"{Launcher} status",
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
        dialog.CloseButtonText = UiText.Get("SshAgentClose", "Close");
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
        ReportError(error switch
        {
            FileNotFoundException => UiText.Get("SshAgentMissing", "Check tools/serialctl.exe in the installation folder."),
            SerialAgentException { Error: SerialAgentError.Busy } => UiText.Get("SshAgentBusy", "This Linux account already has an active share."),
            SerialAgentException { Error: SerialAgentError.UnsafeDirectory } => UiText.Get("SshAgentDirectory", "Check ~/.cache/serial-monitor-ssh permissions and files."),
            SerialAgentException { Error: SerialAgentError.PythonUnavailable } => UiText.Get("SshAgentPython", "Check Linux Python 3 and SSH command access."),
            _ => UiText.Get("SshAgentFailed", "Sharing failed. Check SSH and the serialctl version.")
        });
    }
}

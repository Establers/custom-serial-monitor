using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI.Views;

// Owned by the serial tab, not by visibility of the Plugin inspector. A developer
// can keep working in another panel while the remote client uses this connection.
public sealed partial class PluginGuideView
{
    private MainWindow _serial = null!;
    private SerialTabWindow _host = null!;
    private CancellationTokenSource? _shareLifetime;
    private Task _shareWork = Task.CompletedTask;
    private SerialAgentTarget? _activeTarget;
    private SerialAgentConnection? _shareConnection;
    private SshProfile? _lastProfile;
    private bool _shuttingDown;

    internal void AttachSerialTab(MainWindow serial, SerialTabWindow host)
    {
        _serial = serial;
        _host = host;
        OpenLinuxGuide.Content = UiText.Get("LinuxSkillPage", "Linux plugin");
        InstallLinuxSkill.Content = UiText.Get("LinuxSkillInstall", "Install SSH skill only");
        AppToolTipService.SetToolTip(CopyAgentRequest, UiText.Get("EditorShareHintCopy", "Copy setup instructions for an existing chat."));
        ResetShare(UiText.Get("EditorShareHint", "Use this port from Linux or VS Code Remote-SSH."));
    }

    private void ResetShare(string message)
    {
        _activeTarget = null;
        _model.SharedPortReadOnly = null;
        _shareConnection = null;
        InstallLinuxSkill.IsEnabled = true;
        EditorShare.Content = UiText.Get("EditorShareStart", "Share serial over SSH");
        EditorShare.IsEnabled = true;
        CopyAgentRequest.Visibility = Visibility.Collapsed;
        ShowShareStatus(message);
    }

    private void ShowShareStatus(string text)
    {
        EditorShareStatus.Text = text;
        AppToolTipService.SetToolTip(EditorShareStatus, text);
    }

    private bool IsCurrent(SerialAgentTarget target)
    {
        var model = _serial.Model;
        if (_shuttingDown || model.IsShuttingDown || model.PluginControl?.Ready != true) return false;
        var state = model.AutomationState();
        var minimum = target.ReadOnly ? AutomationScope.ReadOnly : AutomationScope.Full;
        return state.Connected && state.InstanceId == target.InstanceId && state.Port == target.Port &&
            state.SessionGeneration == target.Generation && model.PluginControl.Access.Scope >= minimum;
    }

    private async void EditorShare_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_shuttingDown || (_skillLifetime is not null && _shareLifetime is null)) return;
            if (_shareLifetime is not null)
            {
                await CancelShareAsync();
                return;
            }
            var tab = (IConnectionTab)_serial;
            if (tab.HasDialog) return;
            var model = _serial.Model;
            var state = model.AutomationState();
            if (!state.Connected || model.PluginControl?.Ready != true || model.PluginControl.Access.Scope < AutomationScope.ReadOnly)
            {
                ShowShareStatus(UiText.Get("EditorShareNeedPort", "Connect this port and enable read access under External control."));
                return;
            }

            var form = new SshConnectionForm(_host, _host.SshProfiles, _lastProfile, UiText.Get("EditorShareName", "Profile name"));
            var allowTx = new CheckBox
            {
                Name = "EditorShareTx", Style = SshUi.Style("CompactCheckBoxStyle"),
                Content = UiText.Get("SshAgentTx", "Allow sending commands and capturing RX"),
                IsChecked = false, IsEnabled = model.PluginControl.Access.Scope == AutomationScope.Full
            };
            var panel = new StackPanel { Spacing = 8, MaxWidth = 410 };
            TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.WrapWholeWords };
            panel.Children.Add(SshUi.WithActions(Note($"{state.Port}   ·   {state.BaudRate} bps"), form.Shortcuts));
            panel.Children.Add(Note(UiText.Get("EditorShareServer",
                "Use the same Linux host and account as your terminal.")));
            panel.Children.Add(form.Panel);
            panel.Children.Add(allowTx);
            panel.Children.Add(Note(allowTx.IsEnabled
                ? UiText.Get("SshAgentScope", "This Linux account can read the current connection’s status and captures.")
                : UiText.Get("SshAgentLimited", "Sending requires Full control in Plugin.")));
            panel.Children.Add(Note(UiText.Get("EditorShareConsent",
                "Share only with a trusted account. Python 3 helper location\n~/.cache/serial-monitor-ssh")));
            var dialog = SshUi.Dialog(_serial, UiText.Get("SshAgentTitle", "Share a serial port with Linux"),
                SshUi.Scroll(_serial, panel), UiText.Get("SshAgentStart", "Start sharing"));
            void Update() => dialog.IsPrimaryButtonEnabled = form.CanConnect;
            form.Changed += Update;
            Update();
            var result = await tab.ShowDialogAsync(dialog);
            form.Changed -= Update;
            var profile = form.Profile;
            var login = form.TakeLogin();
            if (result != ContentDialogResult.Primary || !profile.IsValid() || _shuttingDown || _shareLifetime is not null) return;
            var target = new SerialAgentTarget(state.InstanceId!, state.Port, state.SessionGeneration, allowTx.IsChecked != true);
            if (!IsCurrent(target))
            {
                ShowShareStatus(UiText.Get("EditorShareChanged", "Connection or permission changed. Start sharing again."));
                return;
            }
            _lastProfile = profile;
            EditorShare.Content = UiText.Get("SshAgentCancel", "Cancel sharing");
            InstallLinuxSkill.IsEnabled = false;
            ShowShareStatus(UiText.Format("EditorShareStarting", "Connecting to {0}…", profile.DisplayAddress()));
            _shareLifetime = new CancellationTokenSource();
            _shareWork = RunShareAsync(profile, login, target, _shareLifetime);
        }
        catch (Exception error)
        {
            RuntimeDiagnostics.RecordError("Agent.ShareDialog", error);
            ShowShareStatus(UiText.Get("SshAgentFailed", "Sharing failed. Check SSH and serialctl."));
        }
    }

    private async Task RunShareAsync(SshProfile profile, SshLogin login, SerialAgentTarget target, CancellationTokenSource lifetime)
    {
        var queue = DispatcherQueue;
        var token = lifetime.Token;
        var timer = queue.CreateTimer();
        var final = UiText.Get("EditorShareStopped", "Sharing stopped. Your existing SSH session is unaffected.");
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) =>
        {
            if (_shareLifetime != lifetime || token.IsCancellationRequested || IsCurrent(target)) return;
            final = UiText.Get("EditorShareChanged", "Connection or permission changed. Start sharing again.");
            _ = CancelShareAsync();
        };
        var store = _host.SshProfiles;
        var tool = Path.Combine(AppContext.BaseDirectory, "tools", "serialctl.exe");
        try
        {
            timer.Start();
            await Task.Run(async () =>
            {
                if (!File.Exists(tool)) throw new FileNotFoundException("Missing serialctl.exe.", tool);
                using var connection = await OpenAgentConnectionAsync(profile, login, store,
                    (prompt, ct) => SshUi.ConfirmHostAsync(queue, _serial, prompt, ct, () => IsCurrent(target)), token);
                login = default;
                await connection.RunAsync(tool, target, state => queue.TryEnqueue(() =>
                {
                    if (_shareLifetime != lifetime || token.IsCancellationRequested || !IsCurrent(target)) return;
                    _activeTarget = target;
                    _model.SharedPortReadOnly = target.ReadOnly;
                    _shareConnection = connection;
                    InstallLinuxSkill.IsEnabled = true;
                    EditorShare.Content = UiText.Get("SshAgentStop", "Stop sharing");
                    CopyAgentRequest.Content = UiText.Get("EditorShareCopy", "Copy agent prompt");
                    CopyAgentRequest.Visibility = Visibility.Visible;
                    var access = target.ReadOnly ? UiText.Get("SshAgentRead", "Read-only") : UiText.Get("SshAgentWrite", "Send and receive");
                    var phase = state == SerialAgentState.Attached
                        ? UiText.Format("SshAgentAttached", "{0} · Client connected", target.Port)
                        : UiText.Format("SshAgentWaiting", "{0} · Sharing", target.Port);
                    ShowShareStatus($"{phase}   ·   {access}   ·   {profile.DisplayAddress()}");
                }), token);
            }, token);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            RuntimeDiagnostics.RecordError("Agent.Share", error);
            final = error switch
            {
                FileNotFoundException f when f.FileName == tool => UiText.Get("SshAgentMissing", "Check tools/serialctl.exe in the installation folder."),
                SerialAgentException => SshUi.AgentError(error),
                _ => UiText.Get("EditorShareFailed", "Could not share. Check SSH login, host key and server permissions.")
            };
        }
        finally
        {
            timer.Stop();
            _shareLifetime = null;
            lifetime.Dispose();
            if (!_shuttingDown) ResetShare(final);
        }
    }

    private static async Task<SerialAgentConnection> OpenAgentConnectionAsync(SshProfile profile, SshLogin login,
        SshProfileStore store, Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var secret = login.Secret;
        string? savedPin = null;
        if (login.UseSaved) (secret, savedPin) = await store.ReadPasswordAsync(profile, token);
        var connection = await SerialAgentConnection.ConnectAsync(profile, secret, store, confirm, token, savedPin);
        try
        {
            if (login.Save) await store.SavePasswordAsync(profile, secret, connection.HostFingerprint, token);
            try { await store.RememberConnectionAsync(profile, token); }
            catch (Exception error) when (!token.IsCancellationRequested) { RuntimeDiagnostics.RecordError("Agent.Recent", error); }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void CopyAgentRequest_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTarget is not { } target || !IsCurrent(target) || _shareLifetime?.IsCancellationRequested != false) return;
        try
        {
            var package = new DataPackage();
            package.SetText(EditorAgentPrompt.Create(target));
            Clipboard.SetContent(package);
            _model.ActionStatus = UiText.Get("EditorSharePaste", "Copied. Paste into your current chat.");
            ShowFeedback();
        }
        catch (Exception error)
        {
            RuntimeDiagnostics.RecordError("Agent.Copy", error);
            ShowShareStatus(UiText.Get("EditorShareCopyFailed", "Could not copy the prompt. Try again."));
        }
    }

    private async Task CancelShareAsync()
    {
        if (_shareLifetime is { } lifetime && !lifetime.IsCancellationRequested)
        {
            EditorShare.IsEnabled = false;
            InstallLinuxSkill.IsEnabled = false;
            CopyAgentRequest.Visibility = Visibility.Collapsed;
            await lifetime.CancelAsync();
        }
        await _shareWork;
    }

    internal async Task StopSharingAsync()
    {
        _shuttingDown = true;
        try { await Task.WhenAll(CancelShareAsync(), CancelSkillAsync()).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) { RuntimeDiagnostics.RecordError("Agent.Stop", error); }
    }
}

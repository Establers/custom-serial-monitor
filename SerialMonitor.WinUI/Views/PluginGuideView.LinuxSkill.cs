using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class PluginGuideView
{
    private CancellationTokenSource? _skillLifetime;
    private Task _skillWork = Task.CompletedTask;

    private void OpenLinuxGuide_Click(object sender, RoutedEventArgs args)
    {
        _model.SelectedPageIndex = PluginGuideViewModel.LinuxSkillPage;
        ArticleScroll.ChangeView(null, 0, null, true);
    }

    private async void InstallLinuxSkill_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (_shuttingDown || ((IConnectionTab)_serial).HasDialog) return;
            if (_skillLifetime is not null)
            {
                await CancelSkillAsync();
                return;
            }

            // Pin the confirmation to this SSH session. A connection ending while
            // the dialog is open cannot silently switch the destination account.
            var connection = _shareConnection;
            var lifetime = _shareLifetime;
            var destination = _model.LinuxDestination;
            var client = _model.LinuxClients[_model.LinuxClientIndex];
            if (lifetime is not null && (connection is null || lifetime.IsCancellationRequested)) return;
            var panel = new StackPanel { Spacing = 8, MaxWidth = 410 };
            TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.WrapWholeWords };
            SshConnectionForm? form = null;
            var profile = _lastProfile;
            if (connection is null)
            {
                form = new SshConnectionForm(_host, _host.SshProfiles, profile, UiText.Get("EditorShareName", "Profile name"));
                panel.Children.Add(SshUi.WithActions(Note(UiText.Get("LinuxSkillLogin", "Linux account running the agent")), form.Shortcuts));
                panel.Children.Add(form.Panel);
            }
            else
            {
                if (profile is null) return;
                panel.Children.Add(Note(UiText.Format("LinuxSkillReuse", "Connected account: {0}", profile.Address)));
            }
            panel.Children.Add(Note(UiText.Get("LinuxSkillConsent",
                "Custom files are preserved. Sharing and TX permissions stay unchanged.")));
            panel.Children.Add(new TextBlock
            {
                Text = destination == LinuxSkillDestination.Claude
                    ? "~/.claude/skills/serial-monitor-ssh" : "~/.agents/skills/serial-monitor-ssh",
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas")
            });
            var dialog = SshUi.Dialog(_serial, client + " · " + UiText.Get("LinuxSkillTitle", "SSH skill"),
                SshUi.Scroll(_serial, panel), UiText.Get("LinuxSkillApply", "Install or update"));
            void Update() => dialog.IsPrimaryButtonEnabled = form?.CanConnect ?? true;
            if (form is not null) form.Changed += Update;
            Update();
            var result = await ((IConnectionTab)_serial).ShowDialogAsync(dialog);
            if (form is not null) form.Changed -= Update;
            profile = form?.Profile ?? profile;
            var login = form?.TakeLogin() ?? default;
            if (result != ContentDialogResult.Primary || profile is null || !profile.IsValid() || _shuttingDown) return;
            if (_shareLifetime != lifetime || _shareConnection != connection || lifetime?.IsCancellationRequested == true)
            {
                LinuxSkillStatus.Text = UiText.Get("LinuxSkillChanged", "SSH connection changed. Check the account and try again.");
                return;
            }
            _lastProfile = profile;
            _skillLifetime = lifetime is null ? new() : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _skillWork = InstallSkillAsync(profile, login, connection, _skillLifetime, destination, client);
            await _skillWork;
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("LinuxSkill.Dialog", ex);
            LinuxSkillStatus.Text = UiText.Get("LinuxSkillFailed", "Check SSH access and the Linux account's home directory.");
        }
    }

    private async Task InstallSkillAsync(SshProfile profile, SshLogin login,
        SerialAgentConnection? shared, CancellationTokenSource lifetime, LinuxSkillDestination destination, string client)
    {
        var token = lifetime.Token;
        var queue = DispatcherQueue;
        var store = _host.SshProfiles;
        var account = $"{client} · {profile.DisplayAddress()}";
        LinuxClientPicker.IsEnabled = false;
        InstallLinuxSkill.Content = UiText.Get("LinuxSkillCancel", "Cancel install");
        if (shared is null) EditorShare.IsEnabled = false;
        LinuxSkillStatus.Text = UiText.Format("LinuxSkillWorking", "Installing on {0}…", account);
        try
        {
            var result = await Task.Run(async () =>
            {
                using var own = shared is null
                    ? await OpenAgentConnectionAsync(profile, login, store, (prompt, ct) =>
                        SshUi.ConfirmHostAsync(queue, _serial, prompt, ct, () => !_shuttingDown && _skillLifetime == lifetime), token)
                    : null;
                login = default;
                return await (shared ?? own!).InstallSkillAsync(destination, token);
            }, token);
            if (!_shuttingDown)
                LinuxSkillStatus.Text = $"{account} · {InstallationMessage(result)}";
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) RuntimeDiagnostics.RecordError("LinuxSkill.Install", error);
            if (!_shuttingDown) LinuxSkillStatus.Text = account + " · " +
                (token.IsCancellationRequested
                    ? UiText.Get("LinuxSkillCanceled", "Installation interrupted. Run it again to check the result.")
                    : UiText.Get("LinuxSkillFailed", "Check SSH access and the Linux account's home directory."));
        }
        finally
        {
            _skillLifetime = null;
            lifetime.Dispose();
            if (!_shuttingDown)
            {
                LinuxClientPicker.IsEnabled = true;
                InstallLinuxSkill.Content = UiText.Get("LinuxSkillInstall", "Install SSH skill only");
                if (_shareLifetime is null) EditorShare.IsEnabled = true;
                if (LinuxSkillStatus.IsLoaded && _model.SelectedPageIndex == PluginGuideViewModel.LinuxSkillPage)
                    LinuxSkillStatus.StartBringIntoView();
            }
        }
    }

    private static string InstallationMessage(LinuxSkillResult result) => result switch
    {
        LinuxSkillResult.Installed => UiText.Get("LinuxSkillInstalled", "Installed. Open a new chat."),
        LinuxSkillResult.Updated => UiText.Get("LinuxSkillUpdated", "Updated. Open a new chat."),
        LinuxSkillResult.Current => UiText.Get("LinuxSkillCurrent", "This version is already installed."),
        LinuxSkillResult.Conflict => UiText.Get("LinuxSkillConflict", "Existing files preserved. Review the serial-monitor-ssh folder."),
        LinuxSkillResult.Unsafe => UiText.Get("LinuxSkillUnsafe", "Check skill folder ownership, permissions and links."),
        LinuxSkillResult.Busy => UiText.Get("LinuxSkillBusy", "Another installation is in progress. Try again later."),
        LinuxSkillResult.PythonUnavailable => UiText.Get("SshAgentPython", "Check Linux Python 3 and SSH command access."),
        _ => UiText.Get("LinuxSkillFailed", "Check SSH access and the Linux account's home directory.")
    };

    private async Task CancelSkillAsync()
    {
        if (_skillLifetime is { IsCancellationRequested: false } lifetime) await lifetime.CancelAsync();
        await _skillWork;
    }
}

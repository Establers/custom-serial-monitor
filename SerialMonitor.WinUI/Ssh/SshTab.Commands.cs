using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _commands = SshUi.Button(UiText.Get("SshCommands", "Quick commands"), "SshCommands");

    private async Task ShowCommandsAsync()
    {
        if (_session is not { } session || HasDialog || _closed || _connection is not { } connection) return;
        var token = connection.Token;
        var profile = session.Profile;
        if (token.IsCancellationRequested || profile.Address != Profile.Address) return;
        try
        {
            var choices = MainWindow.TabSelector("SshCommandList");
            choices.PlaceholderText = UiText.Get("SshSavedCommands", "Saved commands");
            var name = SshUi.Input("SshCommandName", max: 64);
            var text = SshUi.Input("SshCommandText", max: 2048);
            text.PlaceholderText = "systemctl status myapp";
            text.TextWrapping = TextWrapping.Wrap;
            var save = SshUi.Button(UiText.Get("SshSave", "Save"));
            var remove = SshUi.Button(UiText.Get("SshRemove", "Remove"));
            var info = new TextBlock
            {
                FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Text = UiText.Get("SshCommandNote", "Commands are stored as plain text. Do not save secrets.")
            };
            var form = new StackPanel { MinWidth = 340, Spacing = 8 };
            form.Children.Add(new TextBlock { Text = profile.DisplayAddress(), TextWrapping = TextWrapping.Wrap });
            form.Children.Add(SshUi.WithActions(choices, remove));
            form.Children.Add(MainWindow.CreateDialogField(UiText.Get("DialogName", "Name"), SshUi.WithActions(name, save)));
            form.Children.Add(MainWindow.CreateDialogField(UiText.Get("SshCommandLine", "Command"), text));
            form.Children.Add(info);
            var dialog = SshUi.Dialog(this, _commands.Content.ToString()!, SshUi.Scroll(this, form),
                UiText.Get("SshRun", "Send command"));
            IReadOnlyList<SshCommand> items = [];
            SshCommand Draft() => new(name.Text.Trim(), text.Text);
            void Update()
            {
                save.IsEnabled = choices.IsEnabled && Draft().IsValid();
                remove.IsEnabled = choices.IsEnabled && choices.SelectedIndex >= 0;
                dialog.IsPrimaryButtonEnabled = choices.IsEnabled && SshCommand.IsValidText(text.Text);
            }
            async Task ReloadAsync(SshCommand? add = null, SshCommand? delete = null)
            {
                choices.IsEnabled = false;
                Update();
                try
                {
                    items = await Task.Run(async () =>
                    {
                        if (add is not null) await _store.SaveCommandAsync(profile, add, token);
                        if (delete is not null) _store.RemoveCommand(profile, delete);
                        return await _store.CommandsAsync(profile, token);
                    }, token);
                    choices.ItemsSource = items.Select(c => c.Name).ToArray();
                    choices.SelectedIndex = add is null ? -1 : items.ToList().IndexOf(add);
                    if (delete is not null) name.Text = text.Text = "";
                }
                catch (Exception ex) { info.Text = ex.Message; }
                finally { choices.IsEnabled = true; Update(); }
            }
            choices.SelectionChanged += (_, _) =>
            {
                var index = choices.SelectedIndex;
                if (index >= 0 && index < items.Count)
                {
                    name.Text = items[index].Name;
                    text.Text = items[index].Text;
                }
                Update();
            };
            name.TextChanged += (_, _) => Update();
            text.TextChanged += (_, _) => Update();
            save.Click += async (_, _) => await ReloadAsync(add: Draft());
            remove.Click += async (_, _) => await ReloadAsync(delete: items[choices.SelectedIndex]);
            await ReloadAsync();
            if (token.IsCancellationRequested || _session != session) return;
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary ||
                token.IsCancellationRequested || _session != session || !_terminal.Active || Profile.Address != profile.Address) return;
            if (SshCommand.IsValidText(text.Text) && !session.TrySend(text.Text + "\r"))
                ReportError(UiText.Get("SshSendFailed", "Could not queue the command."));
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }
}

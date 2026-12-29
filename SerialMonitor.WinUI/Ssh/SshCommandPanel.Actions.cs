using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

public sealed partial class SshCommandPanel
{
    private void ActionsClick(object sender, RoutedEventArgs e)
    {
        if (Commands.SelectedItem is SshCommand command) ShowActions(command, CommandActions);
    }

    private void CommandContext(UIElement sender, ContextRequestedEventArgs e)
    {
        var command = CurrentRow(e.OriginalSource as DependencyObject);
        var hasPoint = e.TryGetPosition(Commands, out var point);
        if (!hasPoint) command ??= Commands.SelectedItem as SshCommand;
        if (command is null) return;
        e.Handled = true;
        ShowActions(command, Commands, hasPoint ? point : null);
    }

    private void ShowActions(SshCommand command, FrameworkElement anchor, Point? position = null)
    {
        if (!Current(command)) return;
        Commands.SelectedItem = command;
        _menu?.Hide();
        var menu = _menu = new MenuFlyout();
        void Add(string name, string label, Action action)
        {
            var item = new MenuFlyoutItem { Name = name, Text = label };
            item.Click += (_, _) =>
            {
                if (Current(command) && ReferenceEquals(Commands.SelectedItem, command)) action();
            };
            menu.Items.Add(item);
        }
        Add("CopyCommand", UiText.Get("SshCopyCommand", "Copy command"),
            () => _ = CopyCommandAsync(command, ClipboardTextCopy.CopyAsync));
        Add("EditCommand", UiText.Get("SshCommandEdit", "Edit"), () => Edit(command));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("DeleteCommand", UiText.Get("SshCommandDelete", "Delete command"), () => _ = DeleteAsync(command));
        menu.Closed += (_, _) => { if (_menu == menu) _menu = null; };
        if (position is { } at) menu.ShowAt(anchor, new FlyoutShowOptions { Position = at });
        else menu.ShowAt(anchor);
    }

    private async Task CopyCommandAsync(SshCommand command, Func<string, CancellationToken, Task> copy)
    {
        if (!Current(command)) return;
        try
        {
            await copy(command.Text, _token);
            if (Current(command) && ReferenceEquals(Commands.SelectedItem, command))
            {
                Message("");
                Feedback("✓", UiText.Format("SshCommandCopied", "Copied · {0}", command.Name));
            }
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_token.IsCancellationRequested) Message(ex.Message); }
    }

    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (_original is { } command) await DeleteAsync(command);
    }

    private async Task DeleteAsync(SshCommand command)
    {
        if (_busy || !_tab.CanUseCommands(_session)) return;
        try
        {
            var details = new TextBlock { Text = command.Name + "\n" + command.Text, TextWrapping = TextWrapping.Wrap };
            var dialog = SshUi.Dialog(this, UiText.Get("SshCommandDeletePrompt", "Delete this saved command?"),
                SshUi.Scroll(this, details), UiText.Get("DialogDelete", "Delete"));
            if (await _tab.ShowDialogAsync(dialog) == ContentDialogResult.Primary && _tab.CanUseCommands(_session))
                await RefreshAsync(command, null);
        }
        catch (Exception ex) { Message(ex.Message); }
    }
}

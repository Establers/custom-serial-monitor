using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private async Task EditPermissionsAsync(RemoteEntry entry)
    {
        var folder = _folder;
        if (!SftpService.IsPermissionMode(entry.Mode))
        {
            Message(UiText.Get("SftpSpecialMode", "Items with special permission bits cannot be edited here."));
            return;
        }

        var width = Math.Min(388, Math.Max(300, _tab.XamlRoot.Size.Width - 64));
        var title = UiText.Get("SftpPermissions", "Change permissions");
        var header = new SshActionHeading { Width = width };
        header.SetTarget("\uE72E", title, _session.Profile);
        var dialog = Dialog(_tab, title, "", UiText.Get("SftpApplyMode", "Apply permissions"));
        AutomationProperties.SetName(dialog, title);
        dialog.TitleTemplate = null;
        dialog.Title = header;
        var form = new SftpPermissionForm(dialog, entry, new FileRow(entry).IconStyle) { Width = width };
        dialog.Content = Scroll(_tab, form);
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary || !Current(folder)) return;
        var requested = form.Mode;
        await ChangeAsync(token => _files!.ChangePermissionsAsync(entry, requested, token));
    }
}

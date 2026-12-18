using Microsoft.UI.Xaml;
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

        var form = new StackPanel { Spacing = 8, Width = 308 };
        form.Children.Add(new TextBlock
        {
            Text = _session.Profile.DisplayAddress() + "\n" + entry.Path,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13
        });
        var mode = Input("SftpMode", entry.Mode!, 12);
        mode.Width = 86;
        var caption = UiText.Format("SftpModeLabel", "Permissions (current {0})", entry.Mode!);
        AutomationProperties.SetName(mode, caption);
        form.Children.Add(WithActions(new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center }, mode));

        var grid = new Grid { RowSpacing = 2 };
        var who = new[] { UiText.Get("SftpOwner", "Owner"), UiText.Get("SftpGroup", "Group"), UiText.Get("SftpOthers", "Others") };
        var rights = new[] { UiText.Get("SftpRead", "Read"), UiText.Get("SftpWrite", "Write"), UiText.Get("SftpExecute", "Execute") };
        for (var i = 0; i < 4; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        void Place(FrameworkElement control, int row, int column)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            control.HorizontalAlignment = column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            control.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(control);
        }
        var boxes = new List<CheckBox>();
        var updating = false;
        for (var i = 0; i < 3; i++)
        {
            Place(new TextBlock { Text = rights[i], FontSize = 12 }, 0, i + 1);
            Place(new TextBlock { Text = who[i], FontSize = 13 }, i + 1, 0);
            for (var j = 0; j < 3; j++)
            {
                var box = new CheckBox { Name = $"Permission{i}{j}", Style = Style("CompactCheckBoxStyle") };
                AutomationProperties.SetName(box, $"{who[i]} · {rights[j]}");
                boxes.Add(box);
                Place(box, i + 1, j + 1);
                box.Checked += FromBoxes;
                box.Unchecked += FromBoxes;
            }
        }
        form.Children.Add(grid);
        var hint = new TextBlock { FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap };
        form.Children.Add(hint);
        var dialog = Dialog(_tab, UiText.Get("SftpPermissions", "Change permissions"), Scroll(_tab, form),
            UiText.Get("SerialTabApply", "Apply"));
        dialog.DefaultButton = ContentDialogButton.Primary;

        void FromBoxes(object sender, RoutedEventArgs args)
        {
            if (updating) return;
            var bits = 0;
            foreach (var box in boxes) bits = (bits << 1) | (box.IsChecked == true ? 1 : 0);
            mode.Text = Convert.ToString(bits, 8).PadLeft(3, '0');
        }

        void FromText()
        {
            var valid = SftpService.IsPermissionMode(mode.Text);
            dialog.IsPrimaryButtonEnabled = valid && mode.Text != entry.Mode;
            hint.Text = valid && entry.Directory
                ? UiText.Get("SftpModeFolder", "Only this folder changes. Execute allows entering it.")
                : UiText.Get("SftpModeHint", "Enter three digits from 0 to 7 or use the checkboxes.");
            if (!valid) return;
            var bits = Convert.ToInt32(mode.Text, 8);
            updating = true;
            for (var i = 0; i < boxes.Count; i++) boxes[i].IsChecked = (bits & (256 >> i)) != 0;
            updating = false;
        }
        mode.TextChanged += (_, _) => FromText();
        FromText();
        if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary || !Current(folder)) return;
        var requested = mode.Text;
        await ChangeAsync(token => _files!.ChangePermissionsAsync(entry, requested, token));
    }
}

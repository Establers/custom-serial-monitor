using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal static class SftpEncodingDialog
{
    internal static async Task<(bool Save, RemoteTextEncoding Encoding)?> ChooseAsync(
        IConnectionTab owner, RemoteEntry entry, RemoteTextFile? current = null, bool dirty = false)
    {
        var opening = current is null;
        var file = new TextBlock
        {
            Text = opening ? entry.Name : $"{entry.Name}   ·   {current!.EncodingLabel}",
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        AppToolTipService.SetToolTip(file, entry.Path);
        var content = new StackPanel { Spacing = 12, MinWidth = 288 };
        content.Children.Add(file);
        var open = Mode("SftpEncodingReopen", UiText.Get("SftpEncodingReopen", "Reopen with encoding"));
        var save = Mode("SftpEncodingSave", UiText.Get("SftpEncodingSave", "Save with encoding"));
        if (!opening)
        {
            var modes = new Grid { ColumnSpacing = 6 };
            modes.ColumnDefinitions.Add(new ColumnDefinition());
            modes.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(save, 1);
            modes.Children.Add(open);
            modes.Children.Add(save);
            content.Children.Add(modes);
            (dirty ? save : open).IsChecked = true;
        }
        var selector = MainWindow.TabSelector("SftpEncodingChoice");
        content.Children.Add(CompactForm.Row(UiText.Get("SftpEncoding", "Encoding"), selector, shortLabel: true));
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .8, FontSize = 12 };
        content.Children.Add(hint);
        var dialog = SshUi.Dialog(owner.Page, UiText.Get("SftpFileEncoding", "File encoding"), content, "");
        RemoteTextEncoding[] options = [];

        void Update(bool writing)
        {
            options = Enum.GetValues<RemoteTextEncoding>().Where(x =>
                x != (writing ? RemoteTextEncoding.Auto : RemoteTextEncoding.Utf8Bom)).ToArray();
            selector.ItemsSource = options.Select(x => x switch
            {
                RemoteTextEncoding.Auto => UiText.Get("SftpEncodingAuto", "Auto detect"),
                RemoteTextEncoding.Utf16Le or RemoteTextEncoding.Utf16Be when writing => x.Name() + " BOM",
                _ => x.Name()
            }).ToArray();
            var selected = current?.Format ?? RemoteTextEncoding.Auto;
            if (!writing && selected == RemoteTextEncoding.Utf8Bom) selected = RemoteTextEncoding.Utf8;
            selector.SelectedIndex = Math.Max(0, Array.IndexOf(options, selected));
            dialog.PrimaryButtonText = writing ? UiText.Get("SftpEditorSave", "Save remote") :
                opening ? UiText.Get("SftpEncodingOpen", "Open") : UiText.Get("SftpEncodingOpenAgain", "Reopen");
            hint.Text = writing
                ? UiText.Get("SftpEncodingSaveHint", "Save the current text to the remote file using this encoding.")
                : UiText.Get("SftpEncodingReadHint", "Read the file from the device without modifying it.");
        }

        open.Checked += (_, _) => Update(false);
        save.Checked += (_, _) => Update(true);
        Update(dirty);
        if (await owner.ShowDialogAsync(dialog) != ContentDialogResult.Primary || selector.SelectedIndex < 0)
            return null;
        return (save.IsChecked == true, options[selector.SelectedIndex]);
    }

    private static RadioButton Mode(string name, string label) => new()
    {
        Name = name, Content = label, Style = SshUi.Style("CompactModeRadioButtonStyle"),
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
}

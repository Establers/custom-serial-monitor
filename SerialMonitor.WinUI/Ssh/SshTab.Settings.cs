using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _find = FindButton();

    private static Button FindButton()
    {
        var button = Button("", "SshSearch");
        button.Content = new FontIcon { Glyph = "\uE721", FontSize = 14 };
        button.IsEnabled = false;
        var label = UiText.Get("SshSearch", "Find in terminal");
        AutomationProperties.SetName(button, label);
        AppToolTipService.SetToolTip(button, label + "  " + AppShortcuts.Catalog.Gestures(AppShortcutAction.SshFind)[0]);
        return button;
    }

    internal void SettingsChanged()
    {
        if (_retry is not null && !_host.SshSettings.Reconnect) _retry.Cancel();
        ApplyAppearance();
    }

    public async Task ShowTabSettingsAsync()
    {
        if (_closed || HasDialog) return;
        try
        {
            await _host.EnsureSshSettingsAsync();
            var current = _host.SshSettings;
            var form = new StackPanel { MinWidth = 324, Spacing = 7, Padding = new Thickness(0, 0, 8, 0) };
            ComboBox Choice(string key, string text, string[] items, int index)
            {
                var box = MainWindow.TabSelector(key);
                box.ItemsSource = items;
                box.SelectedIndex = Math.Max(0, index);
                form.Children.Add(MainWindow.ConnectionField(UiText.Get(key, text), box));
                return box;
            }

            CheckBox Toggle(string key, string text, bool value)
            {
                var box = new CheckBox { Name = key, Content = UiText.Get(key, text), IsChecked = value,
                    Style = Style("CompactCheckBoxStyle"), Margin = new Thickness(0, 5, 0, 0) };
                form.Children.Add(box);
                return box;
            }

            var fonts = SshTerminal.Fonts.ToList();
            var family = Choice("SshFont", "Font", fonts.Select(f => f.DisplayName).ToArray(),
                fonts.FindIndex(f => f.Family.ToString() == current.Font));
            var size = Choice("SshSize", "Size", Enumerable.Range(10, 23).Select(i => $"{i} px").ToArray(), current.Size - 10);
            var highlight = Toggle("SshHighlight", "Highlight keywords", current.Highlight);
            var colors = new StackPanel { Spacing = 5 };
            form.Children.Add(colors);
            TextBox Keywords(string key, string text, string initial)
            {
                var input = Input(key, initial, 160);
                input.PlaceholderText = UiText.Get("SshComma", "Separate with commas");
                colors.Children.Add(MainWindow.ConnectionField(UiText.Get(key, text), input));
                return input;
            }
            var red = Keywords("SshRed", "Red", current.Errors);
            var amber = Keywords("SshAmber", "Amber", current.Warnings);
            var green = Keywords("SshGreen", "Green", current.Success);
            var blue = Keywords("SshBlue", "Blue", current.Debug);
            var reconnect = Toggle("SshAuto", "Automatic reconnect", current.Reconnect);
            int[] intervals = [3, 5, 10, 30];
            var interval = Choice("SshRetryInterval", "Retry interval",
                intervals.Select(i => UiText.Format("SshSeconds", "{0} s", i)).ToArray(),
                Array.IndexOf(intervals, current.RetrySeconds));
            var intervalRow = form.Children.Last();
            var hint = new TextBlock { Text = UiText.Get("SshRetryHint", "Retry for up to 2 minutes. Credentials stay in memory only."),
                FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap, MaxWidth = 332, HorizontalAlignment = HorizontalAlignment.Left };
            form.Children.Add(hint);
            void UpdateFields()
            {
                colors.Visibility = highlight.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                intervalRow.Visibility = hint.Visibility = reconnect.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            }
            highlight.Checked += (_, _) => UpdateFields();
            highlight.Unchecked += (_, _) => UpdateFields();
            reconnect.Checked += (_, _) => UpdateFields();
            reconnect.Unchecked += (_, _) => UpdateFields();
            UpdateFields();
            var dialog = Dialog(this, UiText.Get("SshSettings", "SSH settings"), Scroll(this, form), UiText.Get("SerialTabApply", "Apply"));
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || _closed) return;
            await _host.SaveSshSettingsAsync(current with
            {
                Font = fonts[family.SelectedIndex].Family.ToString(), Size = size.SelectedIndex + 10,
                Highlight = highlight.IsChecked == true, Errors = red.Text.Trim(), Warnings = amber.Text.Trim(),
                Success = green.Text.Trim(), Debug = blue.Text.Trim(), Reconnect = reconnect.IsChecked == true,
                RetrySeconds = intervals[interval.SelectedIndex]
            });
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SSH.Preferences", ex); ReportError(ex.Message); }
    }
}

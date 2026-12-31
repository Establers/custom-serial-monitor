using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using Microsoft.UI.Text;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab
{
    private static string PermissionName(TerminalPermission mode) => mode switch
    {
        TerminalPermission.Ask => UiText.Get("TerminalAsk", "Ask every time"),
        TerminalPermission.ReadOnly => UiText.Get("TerminalAccessRead", "Read only"),
        _ => UiText.Get("TerminalAccessWrite", "Read and type")
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 12, Opacity = .78, TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
    };

    private static Button DecisionButton(string id, string text, bool primary = false) => new()
    {
        Name = id, Content = text, HorizontalAlignment = HorizontalAlignment.Stretch,
        Style = SshUi.Style(primary ? "CompactDialogPrimaryButtonStyle" : "CompactDialogButtonStyle")
    };

    private static Border Card(StackPanel content) => new()
    {
        Style = SshUi.Style("CompactRequestCardStyle"), Child = content
    };

    private Border PermissionPanel()
    {
        var panel = new StackPanel { Width = 274, Spacing = 6, Name = "TerminalPermissionPanel" };
        var title = Heading(UiText.Get("TerminalAccessTitle", "Plugin permissions"));
        var scope = Note(UiText.Get("TerminalScope", "All terminals on this PC"));
        scope.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(SshUi.WithActions(title, scope));
        var choices = new StackPanel { Spacing = 2 };
        panel.Children.Add(choices);
        var info = Note("");
        panel.Children.Add(info);
        var ssh = SshUi.Button(UiText.Get("TerminalSsh", "Share via SSH…"), "TerminalSsh");
        var off = SshUi.Button(UiText.Get("TerminalRevoke", "Turn off"), "TerminalRevoke");
        var apply = DecisionButton("TerminalApply", UiText.Get("TerminalGrant", "Allow"), true);
        apply.MinWidth = 76;
        var actions = SshUi.WithActions(ssh, off, apply);
        ssh.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(actions);
        var selected = Access.Mode;
        var rows = new Dictionary<TerminalPermission, (Button Button, FontIcon Check)>();
        Add(TerminalPermission.Ask, "TerminalAsk", "\uE897", UiText.Get("TerminalAskHint", "Confirm each read or input request."));
        Add(TerminalPermission.ReadOnly, "TerminalAllowRead", "\uE890", UiText.Get("TerminalAllowRead", "Read the current screen only."));
        Add(TerminalPermission.ReadWrite, "TerminalAllowInput", "\uE70F", UiText.Get("TerminalAllowInput", "Read the screen and execute commands."));
        void Add(TerminalPermission mode, string name, string glyph, string detail)
        {
            var icon = new FontIcon { Glyph = glyph, FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = PermissionName(mode), FontSize = 13, FontWeight = FontWeights.SemiBold });
            text.Children.Add(Note(detail));
            var check = new FontIcon { Glyph = "\uE73E", FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            var row = SshUi.WithActions(icon, text, check);
            row.ColumnDefinitions[0].Width = new GridLength(21);
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            row.ColumnDefinitions[2].Width = new GridLength(16);
            row.ColumnSpacing = 8;
            var button = new Button { Name = name, Content = row, IsEnabled = Access.Permitted(mode) };
            AutomationProperties.SetName(button, PermissionName(mode) + " · " + detail);
            button.Click += (_, _) => { selected = mode; Refresh(); };
            rows[mode] = (button, check);
            choices.Children.Add(button);
        }
        void Refresh()
        {
            foreach (var (mode, row) in rows)
            {
                row.Check.Visibility = selected == mode ? Visibility.Visible : Visibility.Collapsed;
                row.Button.Style = SshUi.Style(selected == mode ? "CompactSelectedChoiceRowStyle" : "CompactChoiceRowStyle");
                AutomationProperties.SetItemStatus(row.Button, selected == mode ? UiText.Get("TerminalSelected", "Selected") : "");
            }
            var active = Access.Mode is not null;
            off.Visibility = active || Access.SaveFailed ? Visibility.Visible : Visibility.Collapsed;
            if (Access.SaveFailed)
            {
                off.Content = UiText.Get("TerminalRetryOff", "Retry turning off");
                off.Style = SshUi.Style(selected is null ? "CompactDialogPrimaryButtonStyle" : "CompactDialogButtonStyle");
            }
            apply.Content = active ? UiText.Get("SerialTabApply", "Apply") : UiText.Get("TerminalGrant", "Allow");
            apply.IsEnabled = selected is { } modeToApply && Access.Permitted(modeToApply) && selected != Access.Mode;
            apply.Visibility = (active || Access.SaveFailed) && selected == Access.Mode ? Visibility.Collapsed : Visibility.Visible;
            ssh.Visibility = active && selected == Access.Mode ? Visibility.Visible : Visibility.Collapsed;
            ssh.IsEnabled = active && selected == Access.Mode && _live?.AcceptingInput == true;
            if (_remote is not null) ssh.Content = UiText.Get("TerminalSshManage", "SSH sharing");
            info.Text = !Access.Permitted(TerminalPermission.ReadOnly) ? UiText.Get("TerminalAccessBlocked", "Check Plugin permissions.") :
                !Access.Permitted(TerminalPermission.ReadWrite) ? UiText.Get("TerminalAccessFull", "Input requires full control in Plugin.") :
                selected == TerminalPermission.ReadWrite ? UiText.Get("TerminalInputWarning", "Commands can run after a CLI exits. Applies until changed.") :
                UiText.Get("TerminalShareWarning", "For local tools on this account. Saved until changed.");
            if (Access.SaveFailed) info.Text = UiText.Get("TerminalSaveWarning",
                "Access stopped in this window. Retry saving before restarting the app.");
        }
        ssh.Click += (_, _) =>
        {
            _showingSsh = true;
            _flyout.Content = SshPanel();
        };
        off.Click += async (_, _) => { _flyout.Hide(); await Access.SetAsync(null); };
        apply.Click += async (_, _) =>
        {
            if (selected is not { } mode || !Access.Permitted(mode)) return;
            _flyout.Hide();
            await Access.SetAsync(mode);
        };
        Refresh();
        return Card(panel);
    }

    private Border SshPanel()
    {
        var panel = new StackPanel { Name = "TerminalSshPanel", Width = 274, Spacing = 8 };
        panel.Children.Add(Heading(UiText.Get("TerminalSshTitle", "Share this tab via SSH")));
        if (Access.Mode is not { } mode || !Access.Permitted(mode)) return Card(panel);
        panel.Children.Add(Note($"{TabLabel}  ·  {PermissionName(mode)}"));
        var back = DecisionButton("TerminalBack", UiText.Get("TerminalBack", "Back"));
        back.Click += (_, _) => { _showingSsh = false; _flyout.Content = PermissionPanel(); };
        if (_remote?.Remote is { } destination)
        {
            panel.Children.Add(Heading(destination.Address));
            var ready = _remote.Ready;
            panel.Children.Add(Note(ready ? UiText.Get("TerminalSshConnected", "Shared until this SSH session ends.") :
                UiText.Get("TerminalSshWaiting", "Connecting…")));
            var copy = DecisionButton("TerminalSshCopy", UiText.Get("TerminalSshCopy", "Copy Linux command"));
            copy.IsEnabled = ready;
            copy.Click += async (_, _) =>
            {
                try
                {
                    await ClipboardTextCopy.CopyAsync("python3 -I \"$HOME/.cache/serial-monitor-terminal/client-v2.py\" terminal list", CancellationToken.None);
                    copy.Content = UiText.Get("TerminalCopied", "Copied");
                }
                catch (Exception ex) { ReportError(ex.Message); }
            };
            panel.Children.Add(copy);
            var stop = DecisionButton("TerminalSshStop", UiText.Get("TerminalSshStop", "Stop SSH sharing"));
            stop.Click += (_, _) =>
            {
                StopEndpoint(ref _remote);
                _flyout.Hide();
                UpdateAccess();
            };
            panel.Children.Add(MainWindow.TabFieldPair(back, stop));
        }
        else
        {
            var destinations = _host.TerminalDestinations();
            var selector = MainWindow.TabSelector("TerminalSshTarget");
            selector.ItemsSource = destinations;
            selector.DisplayMemberPath = nameof(TerminalDestination.Address);
            selector.PlaceholderText = UiText.Get("TerminalSshChoose", "Select a Linux account");
            AutomationProperties.SetName(selector, selector.PlaceholderText);
            selector.IsEnabled = destinations.Length > 0;
            panel.Children.Add(selector);
            panel.Children.Add(Note(destinations.Length == 0 ? UiText.Get("TerminalSshEmpty", "Connect a Linux account in an SSH tab first.") :
                UiText.Get("TerminalSshNote", "Install a Python 3 helper on this account. Share the live screen, including paths, until disconnected.")));
            var share = DecisionButton("TerminalSshStart", UiText.Get("TerminalSshStart", "Start sharing"), true);
            share.IsEnabled = false;
            selector.SelectionChanged += (_, _) => share.IsEnabled = selector.SelectedItem is TerminalDestination { Active: true };
            share.Click += (_, _) =>
            {
                if (selector.SelectedItem is TerminalDestination target) ShareWith(target, mode);
            };
            panel.Children.Add(MainWindow.TabFieldPair(back, share));
        }
        return Card(panel);
    }
}

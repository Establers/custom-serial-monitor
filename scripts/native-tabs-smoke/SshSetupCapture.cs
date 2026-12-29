public static partial class StartupHook
{
    // Render only the dialog in a disposable test profile. No network login or desktop capture.
    private static async Task CaptureSshSetupAsync(object host, object serial, bool current)
    {
        await CaptureSshTerminalAsync(host, serial, current);
        var store = Field(host, "_sshProfiles");
        var type = store.GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var login = Activator.CreateInstance(type, "Recent board", "board.invalid", 2222, "test", null)!;
        await CaptureLogFolderAsync(host, serial, login, current);
        if (current) await InvokeAsync(store, "RememberConnectionAsync", login, CancellationToken.None);
        Set(Field(serial, "_viewModel"), "ShowMockTestPort", true);
        Call(host, "AddNew");
        await Task.Delay(600);
        var dialog = Dialog(serial);
        Set(dialog, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        var surface = Named(dialog, "BackgroundElement");
        Set(Named(dialog, "TabPort"), "SelectedItem", "MOCK");
        await CaptureElementAsync(surface, "ssh-serial.png");
        var serialWidth = (double)Get(surface, "ActualWidth");
        if (current) CheckConnectionRows(dialog, surface, "TabPort", "TabBaud", "TabMode");
        if (current) Check(Get(dialog, "DefaultButton").ToString() == "Secondary", "Enter creates a serial tab without opening the port");
        Set(Named(dialog, "NewSshTab"), "IsChecked", true);
        await Task.Delay(300);
        var secret = Named(dialog, "SshSecret");
        var method = Named(dialog, "SshMethod");
        if (current) Check(Get(dialog, "DefaultButton").ToString() == "Primary", "Enter connects only in SSH mode");
        Check(!(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Empty login cannot connect");
        Set(Named(dialog, "SshHost"), "Text", "192.168.0.100");
        Set(Named(dialog, "SshUser"), "Text", "root");
        Set(Named(dialog, "SshName"), "Text", "Main board");
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Sample login ready");
        Set(secret, "Password", "demo!");
        if (current)
        {
            var remember = Named(dialog, "SshRememberPassword");
            Check(!(bool)Get(remember, "IsChecked"), "Saving a password requires explicit consent");
            Set(remember, "IsChecked", true);
        }
        await CaptureElementAsync(surface, "ssh-setup.png");
        if (current)
        {
            var getName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
            foreach (var id in new[] { "SshRecent", "SshFavorites", "SshFavoriteToggle" })
            {
                var button = Named(dialog, id);
                Check(getName.Invoke(null, [button]) is string { Length: > 0 } &&
                    !Tree(button).Any(node => node.GetType().Name == "TextBlock" && (string)Get(node, "Text") is { Length: > 0 } text &&
                        text.Any(char.IsLetter)), id + " keeps its accessible label without inline text");
            }
        }
        var favorite = current ? Named(dialog, "SshFavoriteToggle") : null;
        bool HasIcon(string glyph) => Tree(favorite!).Any(node => node.GetType().Name == "FontIcon" && Get(node, "Visibility").ToString() == "Visible" &&
            (string)Get(node, "Glyph") == glyph);
        if (current)
        {
            Check(HasIcon("\uE734") && !HasIcon("\uE72C"), "Empty star adds a new favorite");
            Press(favorite!);
            await Until(() => HasIcon("\uE735"), "Filled star identifies a saved favorite");
            Check(!(bool)Call(store, "HasPassword", Activator.CreateInstance(type, "Main board", "192.168.0.100", 22, "root", null)!)!,
                "Saving a favorite does not save an unverified password");
        }
        Set(method, "SelectedIndex", 1);
        await Until(() => !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Private key path required");
        if (current) Check(!(bool)Get(Named(dialog, "SshRememberPassword"), "IsChecked"),
            "A private key cannot inherit consent to save a password");
        Set(Named(dialog, "SshKeyPath"), "Text", @"C:\Users\dev\.ssh\id_ed25519");
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Sample private key path ready");
        if (current) Check(HasIcon("\uE734") && HasIcon("\uE72C"), "Refresh mark identifies favorite update");
        await CaptureElementAsync(surface, "ssh-key.png");
        if (!current) return;

        var width = (double)Get(surface, "ActualWidth");
        Check(serialWidth is > 0 and <= 361 && Math.Abs(serialWidth - width) < 1, "Switching protocols keeps the compact dialog width");
        CheckConnectionRows(dialog, surface, "SshHost", "SshPort", "SshUser", "SshMethod", "SshKeyPath", "SshSecret", "SshName");
        Set(method, "SelectedIndex", 0);
        foreach (var field in new[] { "SshName", "SshUser", "SshHost", "SshKeyPath" })
            Set(Named(dialog, field), "Text", "");
        await Until(() => !(bool)Get(dialog, "IsSecondaryButtonEnabled"), "Cleared login draft");
        await CheckSshLoginFormAsync(dialog);
        await CheckSetupKeysAsync(dialog, method, secret);
        Set(Named(dialog, "NewSerialTab"), "IsChecked", true);
        Check(Get(dialog, "DefaultButton").ToString() == "Secondary", "Switching back restores the safe serial default");
    }

    private static async Task CaptureLogFolderAsync(object host, object serial, object profile, bool current)
    {
        var type = host.GetType().Assembly.GetType("SerialMonitor.WinUI.SshLogForm")!;
        Func<string, Task> start = _ => throw new InvalidOperationException("The layout fixture must not start logging");
        var form = Activator.CreateInstance(type, Members, null, [host, profile, @"D:\DeviceLogs\board", start], null)!;
        Call(form, "Show", Field(serial, "TabConnectionAction"));
        try
        {
            var path = Field(form, "SshLogDirectory");
            await Until(() => (double)Get(path, "ActualWidth") > 0, "SSH log folder opened");
            var caption = Field(form, "FolderLabel");
            var browse = Field(form, "SshLogBrowse");
            Windows.Foundation.Point Center(object element) => (Windows.Foundation.Point)Call(
                Call(element, "TransformToVisual", form)!, "TransformPoint",
                new Windows.Foundation.Point(0, (double)Get(element, "ActualHeight") / 2))!;
            if (current)
            {
                await Until(() => Get(path, "FocusState").ToString() != "Unfocused" &&
                    (int)Get(path, "SelectionLength") == ((string)Get(path, "Text")).Length, "Folder path selected on open");
                CheckSshFieldName(path, caption);
                Check(Get(browse, "Content").GetType().Name == "FontIcon" &&
                    Xaml("Automation.AutomationProperties").GetMethod("GetName")!.Invoke(null, [browse]) is string { Length: > 0 },
                    "SSH log folder picker has a named icon");
                Check(Center(caption).X + (double)Get(caption, "ActualWidth") <= Center(path).X &&
                    Math.Abs(Center(caption).Y - Center(path).Y) <= 1 && Math.Abs(Center(browse).Y - Center(path).Y) <= 1 &&
                    Center(browse).X + (double)Get(browse, "ActualWidth") <= (double)Get(form, "ActualWidth") + 1,
                    "Folder label, path and Browse fit on the same row");
            }
            var parent = Xaml("Media.VisualTreeHelper").GetMethod("GetParent")!;
            var surface = form;
            while (parent.Invoke(null, [surface]) is { } container && container.GetType().Name != "FlyoutPresenter")
                surface = container;
            // Layout and focus can complete while the flyout's opening animation
            // still gives RenderTargetBitmap a fully transparent border.
            await Task.Delay(450);
            await CaptureElementAsync(surface, "ssh-log-folder.png");
        }
        finally { Call(form, "Close"); }
    }

    private static void CheckSshFieldName(object field, object label)
    {
        var tip = Xaml("Controls.ToolTipService").GetMethod("GetToolTip")!.Invoke(null, [label])!;
        var peer = Activator.CreateInstance(Xaml("Automation.Peers.TextBoxAutomationPeer"), field)!;
        var name = (string)Call(peer, "GetName")!;
        Check(Get(tip, "Content") is string { Length: > 0 } localized && name.Contains(localized) &&
            name.Contains((string)Get(label, "Text")), $"{Get(field, "Name")} announces its short label and localized meaning");
    }

    private static void CheckConnectionRows(object dialog, object surface, params string[] fields)
    {
        Windows.Foundation.Point Origin(object element) => (Windows.Foundation.Point)Call(
            Call(element, "TransformToVisual", surface)!, "TransformPoint", new Windows.Foundation.Point())!;
        var start = Origin(Named(dialog, fields[0])).X;
        var width = (double)Get(surface, "ActualWidth");
        var bottom = 0d;
        foreach (var name in fields)
        {
            var input = Named(dialog, name);
            var label = Named(dialog, name + "Label");
            var point = Origin(input);
            var caption = Origin(label);
            var end = name == "SshKeyPath" ? Named(dialog, "SshBrowse") : input;
            var height = (double)Get(input, "ActualHeight");
            Check(Math.Abs(point.X - start) < 1 && caption.X + (double)Get(label, "ActualWidth") <= point.X &&
                Math.Abs(point.Y + height / 2 - caption.Y - (double)Get(label, "ActualHeight") / 2) <= 1 &&
                point.Y >= bottom && Origin(end).X + (double)Get(end, "ActualWidth") <= width - 12,
                name + " aligns with its label and fits the dialog");
            bottom = point.Y + height;
        }
    }
}

public static partial class StartupHook
{
    // Render only the dialog in a disposable test profile. No network login or desktop capture.
    private static async Task CaptureSshSetupAsync(object host, object serial, bool current)
    {
        await CaptureSshTerminalAsync(host, current);
        if (current)
        {
            var store = Field(host, "_sshProfiles");
            var type = store.GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
            var login = Activator.CreateInstance(type, "Recent board", "board.invalid", 2222, "test", null)!;
            await InvokeAsync(store, "RememberConnectionAsync", login, CancellationToken.None);
        }
        Call(host, "AddNew");
        await Task.Delay(600);
        var dialog = Dialog(serial);
        Set(dialog, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        var surface = Named(dialog, "BackgroundElement");
        var serialWidth = (double)Get(surface, "ActualWidth");
        if (current) Check(Get(dialog, "DefaultButton").ToString() == "Primary", "Connect is the default for a new tab");
        Set(Named(dialog, "NewSshTab"), "IsChecked", true);
        await Task.Delay(300);
        var secret = Named(dialog, "SshSecret");
        var method = Named(dialog, "SshMethod");
        Check(!(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Empty login cannot connect");
        Set(Named(dialog, "SshHost"), "Text", "192.168.0.100");
        Set(Named(dialog, "SshUser"), "Text", "root");
        Set(Named(dialog, "SshName"), "Text", "Main board");
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Sample login ready");
        Set(secret, "Password", "demo!");
        await CaptureElementAsync(surface, "ssh-setup.png");
        Set(method, "SelectedIndex", 1);
        await Until(() => !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Private key path required");
        Set(Named(dialog, "SshKeyPath"), "Text", @"C:\Users\dev\.ssh\id_ed25519");
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Sample private key path ready");
        await CaptureElementAsync(surface, "ssh-key.png");
        if (!current) return;

        var width = (double)Get(surface, "ActualWidth");
        Check(serialWidth is > 0 and <= 361 && Math.Abs(serialWidth - width) < 1, "Switching protocols keeps the compact dialog width");
        double Width(string name) => (double)Get(Named(dialog, name), "ActualWidth");
        Check(Width("SshHost") + Width("SshPort") + 10 <= width - 24, "Host and port fit inside the dialog");
        Check(Width("SshKeyPath") + Width("SshBrowse") + 4 <= width - 24, "Key file and browse button fit inside the dialog");
        Set(method, "SelectedIndex", 0);
        foreach (var field in new[] { "SshName", "SshUser", "SshHost", "SshKeyPath" })
            Set(Named(dialog, field), "Text", "");
        await Until(() => !(bool)Get(dialog, "IsSecondaryButtonEnabled"), "Cleared login draft");
        await CheckSshLoginFormAsync(dialog);
        await CheckSetupKeysAsync(dialog, method, secret);
    }
}

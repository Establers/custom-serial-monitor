using System.Collections;

// No network or real credentials. Exercise mixed pages during a running MOCK capture.
public static partial class StartupHook
{
    private static async Task CheckSshTabAsync(object host, object serial, object model)
    {
        var group = Get(model, "TabGroup");
        var tabs = (IList)Get(group, "Tabs");
        var count = tabs.Count;
        var store = Field(host, "_sshProfiles");
        var profileType = store.GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var login = Activator.CreateInstance(profileType, "Recent board", "board.invalid", 2222, "test", null)!;
        await InvokeAsync(store, "RememberConnectionAsync", login, CancellationToken.None);
        Call(host, "AddNew");
        await Task.Delay(450);
        var setup = Dialog(serial);
        var surface = Named(setup, "BackgroundElement");
        var serialWidth = (double)Get(surface, "ActualWidth");
        Set(Named(setup, "NewSshTab"), "IsChecked", true);
        await Task.Delay(200);
        Check(serialWidth is > 0 and <= 361 && Math.Abs((double)Get(surface, "ActualWidth") - serialWidth) < 1,
            "Switching to SSH keeps the compact serial setup width");
        Check(!(bool)Get(setup, "IsPrimaryButtonEnabled") && !(bool)Get(setup, "IsSecondaryButtonEnabled"),
            "SSH requires host and user");
        await CheckSshLoginFormAsync(setup);
        Set(Named(setup, "SshSecret"), "Password", "do-not-retain");
        Set(Named(setup, "SshRememberPassword"), "IsChecked", true);
        Press(Named(setup, "SecondaryButton"));
        await Until(() => Field(host, "_active") != serial, "SSH created without connecting");
        Check(!(bool)Call(store, "HasPassword", login)!, "Create tab does not save an unverified password");
        var ssh = Field(host, "_active");
        var items = (IDictionary)Field(host, "_items");
        var strip = Get(((IList)Field(host, "_bars"))[0]!, "Strip");
        var serialItem = items[serial]!;
        await CheckTabWidthsAsync(strip, serialItem, items[ssh]!);
        Check(ssh.GetType().Name == "SshTab" && tabs.Count == count && Get(group, "Active") is null,
            "SSH has no serial automation target or log allocation");
        Check((bool)Get(model, "FileLoggingActive") && (bool)Get(model, "IsConnected"),
            "Serial capture stays live while SSH is active");
        Check(!Tree(ssh).Any(x => x.GetType().Name is "PasswordBox" or "ModbusRtuView"),
            "SSH keeps neither the password control nor serial tools");
        await CheckOverlappingSshSettingsAsync(ssh, serial);
        await CheckSshRendererRecoveryAsync(ssh);
        await InvokeAsync(host, "CloseTabAsync", ssh);
        Call(host, "Reopen");
        var reopened = Field(host, "_active");
        Check(Get(reopened, "Profile").Equals(Get(ssh, "Profile")) && Field(reopened, "_connection") is null,
            "Reopened SSH tab is disconnected");
        // Reopen attaches the page before the tab strip measures its new
        // containers. Sample a settled baseline just as for the first pair.
        await Until(() => (double)Get(serialItem, "ActualWidth") > 100 &&
            Math.Abs((double)Get(items[reopened]!, "ActualWidth") - (double)Get(serialItem, "ActualWidth")) < 1,
            "Reopened SSH and serial tabs have their full widths");
        var fullWidth = (double)Get(serialItem, "ActualWidth");
        var limit = (double)Get(strip, "MaxWidth");
        Set(strip, "MaxWidth", 210d);
        await Until(() => Math.Abs((double)Get(serialItem, "ActualWidth") - 140) < 1,
            "Overflow preserves the minimum width for the tab name and port");
        await InvokeAsync(host, "CloseTabAsync", reopened);
        await Until(() => Math.Abs((double)Get(serialItem, "ActualWidth") - fullWidth) < 1,
            "Closing the overflow tab releases the scroll buttons' space");
        Set(strip, "MaxWidth", limit);
        Check(Get(group, "Active") == model && tabs.Count == count, "Serial tab active again");
    }

    private static async Task CheckTabWidthsAsync(object strip, object serial, object ssh)
    {
        double Width(object item) => (double)Get(item, "ActualWidth");
        bool EqualWidths() => Math.Abs(Width(serial) - Width(ssh)) < 1;

        await Until(() => Width(ssh) > 0, "SSH tab arranged");
        var fullWidth = Width(serial);
        Check(EqualWidths() && Math.Abs(fullWidth - 164) < 1,
            "Recording serial and long SSH tabs share the full width");

        var limit = (double)Get(strip, "MaxWidth");
        Set(strip, "MaxWidth", 340d);
        await Until(() => Width(serial) > 140 && Width(serial) < fullWidth && EqualWidths(),
            "Both tabs shrink equally when space runs out");
        Set(strip, "MaxWidth", limit);
        await Until(() => Math.Abs(Width(serial) - fullWidth) < 1 && EqualWidths(),
            "Both tabs regain their original width when space returns");
    }

    private static async Task CheckSshLoginFormAsync(object setup)
    {
        var secret = Named(setup, "SshSecret");
        var host = Named(setup, "SshHost");
        var user = Named(setup, "SshUser");
        var method = Named(setup, "SshMethod");
        var recent = Named(setup, "SshRecent");
        await Until(() => (bool)Get(recent, "IsEnabled") && (double)Get(secret, "ActualHeight") > 0,
            "Recent logins and compact login form ready");
        Check((double)Get(secret, "ActualHeight") == (double)Get(host, "ActualHeight") &&
            Math.Abs((double)Get(secret, "ActualWidth") - (double)Get(user, "ActualWidth")) < 1 &&
            (double)Get(secret, "FontSize") == (double)Get(host, "FontSize") &&
            (string)Get(secret, "PasswordChar") == "•" && Get(secret, "Header") is null,
            "Password uses the same compact field size as user, a separate label and a small mask");
        Check((bool)Get(Named(setup, "SshFavorites"), "IsEnabled") && (string)Get(host, "Text") == "" &&
            (string)Get(user, "Text") == "", "SSH shows history and favorites without preselecting a login");
        Set(secret, "Password", "earlier-password");
        Press(recent);
        var menu = Get(recent, "Flyout");
        var items = (IEnumerable)Get(menu, "Items");
        await Until(() => (bool)Get(menu, "IsOpen") && items.Cast<object>().Any(), "Recent login menu opened");
        var item = items.Cast<object>().First();
        Check(((string)Get(item, "Text")).Contains("test@board.invalid:2222"), "Recent login shows the account and endpoint");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), item)!, "Invoke");
        await Until(() => (bool)Get(setup, "IsSecondaryButtonEnabled") && !(bool)Get(menu, "IsOpen"),
            "Recent login fills a draft");
        Check((string)Get(secret, "Password") == "" && (string)Get(host, "Text") == "board.invalid" &&
            (string)Get(user, "Text") == "test" && (string)Get(Named(setup, "SshPort"), "Text") == "2222",
            "Loading a recent login clears the previous password");
        Set(secret, "Password", "example");
        Set(method, "SelectedIndex", 1);
        await Until(() => !(bool)Get(setup, "IsSecondaryButtonEnabled") && (string)Get(secret, "Password") == "",
            "Key authentication needs a file and clears the password");
        Set(Named(setup, "SshKeyPath"), "Text", Path.Combine(Path.GetTempPath(), "id_ed25519"));
        await Until(() => (bool)Get(setup, "IsSecondaryButtonEnabled"), "Private key draft ready");
        Set(secret, "Password", "passphrase");
        Set(method, "SelectedIndex", 0);
        await Until(() => (string)Get(secret, "Password") == "" && (bool)Get(setup, "IsSecondaryButtonEnabled"),
            "Password mode clears the key passphrase");
        Set(secret, "Password", "old-login");
        Set(Named(setup, "NewSerialTab"), "IsChecked", true);
        await Until(() => (string)Get(secret, "Password") == "", "Serial mode clears the SSH password");
        Set(Named(setup, "NewSshTab"), "IsChecked", true);
        await Until(() => (bool)Get(setup, "IsPrimaryButtonEnabled"), "SSH draft restored without the password");
    }

    private static async Task CheckSshRendererRecoveryAsync(object ssh)
    {
        // Use the real local WebView2 page, but simulate a failed renderer
        // without killing the browser shared by the running serial capture.
        await InvokeAsync(ssh, "InitializeTerminalAsync");
        var original = Field(ssh, "_terminal");
        var startup = Field(original, "_startup");
        Check((bool)Get(startup, "Ready"), "SSH terminal completed its ready handshake");
        await InvokeAsync(ssh, "InitializeTerminalAsync");
        Check(Field(ssh, "_terminal") == original, "Healthy SSH renderer reused");
        Call(startup, "Retire");
        await InvokeAsync(ssh, "InitializeTerminalAsync");
        var replacement = Field(ssh, "_terminal");
        Check(original != replacement && (bool)Field(original, "_closed") &&
            (bool)Get(Field(replacement, "_startup"), "Ready") && (bool)Get(replacement, "Active"),
            "Retired SSH renderer closed and replaced with an active, ready WebView");
        Check(Tree(ssh).Count(x => x.GetType().Name == "WebView2") == 1, "One SSH WebView after recovery");
    }

    private static async Task CheckOverlappingSshSettingsAsync(object ssh, object serial)
    {
        // Use Apply on a disconnected tab so this exercise never opens a socket.
        // Hold the old session's cleanup open across the dialog-to-profile handoff.
        var first = InvokeAsync(ssh, "ShowConnectionAsync");
        await Task.Delay(450);
        var setup = Dialog(serial);
        Check(Get(setup, "DefaultButton").ToString() == "Primary", "Enter submits the SSH reconnect form");
        Set(Named(setup, "SshUser"), "Text", "first");
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var old = new CancellationTokenSource();
        var connection = ssh.GetType().GetField("_connection", Members)!;
        connection.SetValue(ssh, old);
        ssh.GetType().GetField("_running", Members)!.SetValue(ssh, drain.Task);
        try
        {
            Press(Named(setup, "SecondaryButton"));
            await Until(() => old.IsCancellationRequested, "Old connection is closing");
            Check(!first.IsCompleted && !(bool)Get(Named(ssh, "SshConnect"), "IsEnabled"),
                "Reconnect stays disabled while cleanup is pending");
            var second = InvokeAsync(ssh, "ShowConnectionAsync");
            Check(second.IsCompletedSuccessfully && !(bool)Get(ssh, "HasDialog"),
                "Tab settings cannot queue another login behind the same cleanup");
        }
        finally
        {
            connection.SetValue(ssh, null);
            drain.TrySetResult();
        }
        await first;
        Check((string)Get(Get(ssh, "Profile"), "User") == "first" &&
            (bool)Get(Named(ssh, "SshConnect"), "IsEnabled"), "Only the confirmed login is applied");
    }
}

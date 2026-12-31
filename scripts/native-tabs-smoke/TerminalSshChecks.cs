using Windows.Foundation;

public static partial class StartupHook
{
    private static async Task CheckTerminalSshAsync(object host, object serial, object tab, object web, object flyout,
        Func<Task<object>> openAccess)
    {
        static string Setting(string name) => Environment.GetEnvironmentVariable("SM_TEST_TERMINAL_" + name)!;
        var store = Field(host, "_sshProfiles");
        var profile = Activator.CreateInstance(store.GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!,
            "Terminal test", "127.0.0.1", int.Parse(Setting("PORT")), "test", null)!;
        Call(host, "OpenSsh", profile, null);
        var ssh = Field(host, "_active");
        await Until(() => (bool)Get(ssh, "IsLoaded"), "Loopback SSH tab loaded");
        await InvokeAsync(ssh, "InitializeTerminalAsync");
        var login = Activator.CreateInstance(ssh.GetType().Assembly.GetType("SerialMonitor.WinUI.SshLogin")!,
            Setting("PASSWORD"), false, false)!;
        Call(ssh, "Connect", login);
        await Until(() => (bool)Get(ssh, "HasDialog"), "SSH loopback key confirmation");
        await Task.Delay(450);
        var key = Dialog(serial);
        Check(((string)Get(Get(key, "Content"), "Text")).Contains(Setting("PIN")), "Expected test SSH identity");
        Confirm(key);
        await Until(() => (bool)Get(ssh, "CanBrowseFiles"), "SSH session authenticated");
        Call(host, "Select", tab);
        await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
            """terminal.input('"%SERIAL_TABS_CONTROL_PROBE%" terminal-demo\r',true)""")!;
        var permissions = await openAccess();
        await CaptureElementAsync(permissions, "permissions-active.png");
        Press(Named(permissions, "TerminalSsh"));
        await Until(() => Get(flyout, "Content") != permissions, "SSH destination panel");
        var panel = Get(flyout, "Content");
        var selector = Named(panel, "TerminalSshTarget");
        Check((int)Get(selector, "SelectedIndex") == -1 && !(bool)Get(Named(panel, "TerminalSshStart"), "IsEnabled") &&
            Field(tab, "_remote") is null, "SSH access requires deliberate account selection");
        Set(selector, "SelectedIndex", 0);
        await CaptureElementAsync(panel, "permissions-ssh.png");
        Press(Named(panel, "TerminalSshStart"));
        await Until(() => Field(tab, "_remote") is { } endpoint && (bool)Get(endpoint, "Ready"), "SSH terminal worker ready");
        Check(Get(Field(tab, "_remote"), "Grant") != Get(Field(tab, "_local"), "Grant"), "Independent SSH and local grants");
        Call(flyout, "Hide");
        var root = Setting("ROOT");
        for (var i = 0; i < 650 && !File.Exists(Path.Combine(root, "complete")); i++)
        {
            if (File.Exists(Path.Combine(root, "failed"))) throw new InvalidOperationException("WSL terminal fixture failed");
            await Task.Delay(100);
        }
        Check(File.Exists(Path.Combine(root, "complete")), "WSL CLI and MCP operated the real terminal");
        Call(host, "Select", ssh);
        Press(Field(ssh, "_disconnect"));
        await Until(() => Field(tab, "_remote") is null, "Disconnect revokes the SSH terminal endpoint");
        Check(Field(tab, "_local") is { } local && (bool)Get(local, "Ready"), "Disconnect preserves local preference");
        await Until(() => Field(ssh, "_connection") is null, "SSH cleanup completed");
        await InvokeAsync(host, "CloseTabAsync", ssh);
        Call(host, "Select", tab);
    }
}

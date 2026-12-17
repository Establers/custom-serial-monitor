using System.Collections;

// No network or real credentials. Exercise mixed pages during a running MOCK capture.
public static partial class StartupHook
{
    private static async Task CheckSshTabAsync(object host, object serial, object model)
    {
        var group = Get(model, "TabGroup");
        var tabs = (IList)Get(group, "Tabs");
        var count = tabs.Count;
        Call(host, "AddNew");
        await Task.Delay(450);
        var setup = Dialog(serial);
        Set(Named(setup, "NewSshTab"), "IsChecked", true);
        await Task.Delay(200);
        Check(!(bool)Get(setup, "IsPrimaryButtonEnabled") && !(bool)Get(setup, "IsSecondaryButtonEnabled"),
            "SSH requires host and user");
        Set(Named(setup, "SshHost"), "Text", "board.invalid");
        Set(Named(setup, "SshUser"), "Text", "test");
        await Until(() => (bool)Get(setup, "IsSecondaryButtonEnabled"), "SSH draft ready");
        Set(Named(setup, "SshSecret"), "Password", "do-not-retain");
        Press(Named(setup, "SecondaryButton"));
        await Until(() => Field(host, "_active") != serial, "SSH created without connecting");
        var ssh = Field(host, "_active");
        Check(ssh.GetType().Name == "SshTab" && tabs.Count == count && Get(group, "Active") is null,
            "SSH has no serial automation target or log allocation");
        Check((bool)Get(model, "FileLoggingActive") && (bool)Get(model, "IsConnected"),
            "Serial capture stays live while SSH is active");
        Check(!Tree(ssh).Any(x => x.GetType().Name is "PasswordBox" or "ModbusRtuView"),
            "SSH keeps neither the password control nor serial tools");
        await CheckOverlappingSshSettingsAsync(ssh, serial);
        await InvokeAsync(host, "CloseTabAsync", ssh);
        Call(host, "Reopen");
        var reopened = Field(host, "_active");
        Check(Get(reopened, "Profile").Equals(Get(ssh, "Profile")) && Field(reopened, "_connection") is null,
            "Reopened SSH tab is disconnected");
        await InvokeAsync(host, "CloseTabAsync", reopened);
        Check(Get(group, "Active") == model && tabs.Count == count, "Serial tab active again");
    }

    private static async Task CheckOverlappingSshSettingsAsync(object ssh, object serial)
    {
        // Use Apply on a disconnected tab so this exercise never opens a socket.
        // Hold the old session's cleanup open across the dialog-to-profile handoff.
        var first = InvokeAsync(ssh, "ShowTabSettingsAsync");
        await Task.Delay(450);
        var setup = Dialog(serial);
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
            var second = InvokeAsync(ssh, "ShowTabSettingsAsync");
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

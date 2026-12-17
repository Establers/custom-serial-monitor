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
        await InvokeAsync(host, "CloseTabAsync", ssh);
        Call(host, "Reopen");
        var reopened = Field(host, "_active");
        Check(Get(reopened, "Profile").Equals(Get(ssh, "Profile")) && Field(reopened, "_connection") is null,
            "Reopened SSH tab is disconnected");
        await InvokeAsync(host, "CloseTabAsync", reopened);
        Check(Get(group, "Active") == model && tabs.Count == count, "Serial tab active again");
    }
}

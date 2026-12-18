public static partial class StartupHook
{
    private static async Task<string> StartSshLogAsync(object tab, object serial, string directory, bool capture)
    {
        Check(Tree(tab).Any(node => node.GetType().Name == "Button" && (string)Get(node, "Name") == "SshLog"),
            "SSH toolbar offers output logging");
        var button = Named(tab, "SshLog");
        await Until(() => (bool)Get(button, "IsEnabled"), "Logging available on a connected tab");
        if (capture)
        {
            var occupied = directory + ".file";
            File.WriteAllText(occupied, "unrelated data");
            Press(button);
            await Until(() => (bool)Get(tab, "HasDialog"), "Log folder dialog for an invalid destination");
            await Task.Delay(400);
            var invalid = Dialog(serial);
            Set(Named(invalid, "SshLogDirectory"), "Text", occupied);
            await Until(() => (bool)Get(invalid, "IsPrimaryButtonEnabled"), "Submit an occupied path");
            Confirm(invalid);
            await Until(() => (bool)Get(button, "IsEnabled") && Get(Field(tab, "_status"), "Visibility").ToString() == "Visible",
                "A logging error is visible and leaves SSH available");
            Check(File.ReadAllText(occupied) == "unrelated data", "Starting a log never replaces an existing file");
        }
        var existing = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.log") : [];
        Press(button);
        await Until(() => (bool)Get(tab, "HasDialog"), "Choose a folder for SSH output");
        await Task.Delay(400);
        var dialog = Dialog(serial);
        var path = Named(dialog, "SshLogDirectory");
        if (capture)
        {
            Set(path, "Text", "relative");
            await Until(() => !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Relative paths cannot start logging");
            Set(path, "Text", @"D:\DeviceLogs\board");
            await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Absolute folder enables recording");
            await CaptureElementAsync(Named(dialog, "BackgroundElement"), "ssh-log-start.png");
        }
        Set(path, "Text", directory);
        Confirm(dialog);
        await Until(() => Directory.Exists(directory) && Directory.GetFiles(directory, "*.log").Length > existing.Length &&
            (bool)Get(button, "IsEnabled"), "SSH output file opened");
        if (capture) await CaptureElementAsync(Get(Get(button, "Parent"), "Parent"), "ssh-logging.png");
        return Directory.GetFiles(directory, "*.log").Except(existing).Single();
    }

    private static async Task CheckLoggedOutputAsync(object tab, string path, string text)
    {
        Check((bool)Call(Field(tab, "_session"), "TrySend", text)!, "Send loopback marker");
        await Until(() => ReadActiveLog(path).Contains(text), "Output reaches the log before disconnect");
    }

    private static string ReadActiveLog(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static bool CanOpenExclusively(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }
}

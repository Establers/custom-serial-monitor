public static partial class StartupHook
{
    private static async Task<string> StartSshLogAsync(object tab, string directory, bool capture)
    {
        Check(Tree(tab).Any(node => node.GetType().Name == "Button" && (string)Get(node, "Name") == "SshLog"),
            "SSH toolbar offers output logging");
        var button = Named(tab, "SshLog");
        await Until(() => (bool)Get(button, "IsEnabled"), "Logging available on a connected tab");
        object? LogPanel()
        {
            var popups = (System.Collections.IEnumerable)Xaml("Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!
                .Invoke(null, [Get(button, "XamlRoot")])!;
            return popups.Cast<object>().SelectMany(p => Tree(Get(p, "Child")))
                .FirstOrDefault(x => x.GetType().Name == "FlyoutPresenter" &&
                    Tree(x).Any(node => node.GetType().GetProperty("Name")?.GetValue(node) as string == "SshLogDirectory"));
        }
        var existing = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.log") : [];
        Press(button);
        await Until(() => LogPanel() is not null, "Log settings open under the toolbar");
        Check(!(bool)Get(tab, "HasDialog"), "No blocking dialog for logging");
        await Task.Delay(300);
        var panel = LogPanel()!;
        // RenderTargetBitmap can return transparent pixels for FlyoutPresenter.
        // Its template border contains the actual surface, including its padding.
        var surface = Tree(panel).First(x => x.GetType().Name == "Border");
        var start = Named(panel, "SshLogStart");
        var path = Named(panel, "SshLogDirectory");
        bool CanStart() => (bool)Get(start, "IsEnabled");
        bool HasError() => Get(Named(panel, "SshLogProblem"), "Visibility").ToString() == "Visible";
        if (capture)
        {
            Set(path, "Text", @"D:\DeviceLogs\board");
            await Until(() => CanStart() && !HasError(), "Absolute folder enables recording");
            await CaptureElementAsync(surface, "ssh-log-start.png");
            var occupied = directory + ".file";
            File.WriteAllText(occupied, "unrelated data");
            Set(path, "Text", occupied);
            await Until(CanStart, "Submit an occupied path");
            Press(start);
            await Task.Delay(500);
            Check(LogPanel() is not null, "Log setup stays open after write error");
            await Until(() => CanStart() && HasError() && LogPanel() is not null,
                "Correct a log error without reopening the flyout");
            Check(File.ReadAllText(occupied) == "unrelated data" && (string)Get(path, "Text") == occupied,
                "Keep the existing file and the typed folder");
            Set(path, "Text", "relative");
            await Until(() => !CanStart() && HasError(), "Relative paths cannot start logging");
            await CaptureElementAsync(surface, "ssh-log-invalid.png");
            Set(path, "Text", @"D:\DeviceLogs\board");
            await Until(() => CanStart() && !HasError(), "Correcting the path clears the error");
            Set(panel, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
            await Task.Delay(300);
            await CaptureElementAsync(surface, "ssh-log-start-light.png");
            PostSetupKey(27, 1);
            await Until(() => LogPanel() is null && (bool)Get(button, "IsEnabled"), "Escape dismisses log setup");
            Check(!Directory.Exists(directory), "Closing setup does not start a recording");
            Press(button);
            await Until(() => LogPanel() is not null, "Log settings reopen");
            await Task.Delay(300);
            path = Named(LogPanel()!, "SshLogDirectory");
            start = Named(LogPanel()!, "SshLogStart");
        }
        Set(path, "Text", directory);
        await Until(CanStart, "Recording can start");
        if (capture)
        {
            Call(path, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
            PostSetupKey(13, 0x1c);
        }
        else Press(start);
        await Until(() => Directory.Exists(directory) && Directory.GetFiles(directory, "*.log").Length > existing.Length &&
            LogPanel() is null && (bool)Get(button, "IsEnabled"), "SSH output file opened");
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

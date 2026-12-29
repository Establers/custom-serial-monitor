public static partial class StartupHook
{
    private static async Task CheckSplitInspectorAsync(object host, object first, object second)
    {
        var a = Get(first, "Model");
        var b = Get(second, "Model");
        var root = Path.GetDirectoryName(Output)!;
        var folderA = Path.Combine(root, "port-a");
        var folderB = Path.Combine(root, "port-b");
        Set(Get(a, "SerialTab"), "Alias", "UART A");
        Set(Get(b, "SerialTab"), "Alias", "UART B");
        Call(host, "Select", second);
        var scale = (double)Get(Get(first, "XamlRoot"), "RasterizationScale");
        Call(Get(host, "AppWindow"), "Resize", new Windows.Graphics.SizeInt32((int)(1070 * scale), (int)(650 * scale)));
        await Task.Delay(400);
        foreach (var page in new[] { first, second })
            Check((double)Get(Field(page, "ConnectionToolbarScrollViewer"), "ScrollableWidth") < 1,
                "Both connection toolbars fit with the state, speed, recording and export controls");
        foreach (var (model, folder) in new[] { (a, folderA), (b, folderB) })
        {
            Check((string)Get(model, "SelectedActualPortName") == "MOCK" && (bool)Get(model, "IsConnected"),
                "Split inspector checks use live MOCK ports only");
            await InvokeAsync(model, "SetLogSaveDirectoryFromPickerAsync", folder);
            Check((string)Get(model, "LogSaveDirectory") == folder, "Isolated log folder for each port");
            Set(model, "LogFileName", "capture.log");
        }

        async Task Activate(object page, string tab)
        {
            Call(host, "Select", page);
            Call(host, "ShowSplitTools", page);
            Set(Field(page, "InspectorTabView"), "SelectedItem", Field(page, tab + "TabViewItem"));
            await Until(() => (bool)Get(Field(page, tab + "Form"), "IsLoaded") &&
                ShownInRow(Field(page, "InspectorPanel")), "Activated " + tab);
            var owner = Field(page, "SplitToolOwner");
            Check(ShownInRow(owner) && ((string)Get(owner, "Text")).Contains(page == first ? "UART A" : "UART B") &&
                Get(Field(page, "InspectorPanel"), "DataContext") == Get(page, "Model"),
                "The shared inspector belongs to the active serial tab");
        }

        object Navigation(object form) => Field(form,
            ShownInRow(Field(form, "CompactSections")) ? "CompactSections" : "WideSections");
        async Task Edit(object input, string text, object form)
        {
            await Until(() => (double)Get(input, "ActualHeight") > 0 && (bool)Get(input, "IsEnabled"),
                "Editor ready");
            FocusGroupControl(input);
            Call(input, "SelectAll");
            Set(input, "SelectedText", text);
            FocusGroupControl(Navigation(form));
        }

        await Activate(first, "Log");
        var log = Field(first, "LogForm");
        await CheckBusyFolderValidationAsync(a, folderA);
        Press(Field(first, "LogFolderLink"));
        await Until(() => ShownInRow(Field(first, "LogDestinationPage")), "Folder link opens location settings");
        var invalid = Path.Combine(folderA, "invalid?name");
        await Edit(Field(first, "LogDirectoryBox"), invalid, log);
        await Until(() => (string)Get(a, "LogDirectoryInput") == invalid &&
            (bool)Get(a, "CanEditLogSaveDirectory"), "Invalid folder stays editable");
        Set(Navigation(log), "SelectedIndex", 0);
        await Until(() => ShownInRow(Field(first, "LogStartFolderError")) &&
            !(bool)Get(Field(first, "LogStartButton"), "IsEnabled") &&
            !(bool)Get(Field(first, "ToggleLogButton"), "IsEnabled"), "Both start actions blocked only for A");
        await InvokeAsync(a, "ToggleFileLoggingAsync");
        Check(!(bool)Get(a, "FileLoggingEnabled") && !Directory.EnumerateFiles(folderA).Any(),
            "A rejected folder cannot silently start logging to the previous path");

        await Activate(second, "Log");
        Press(Field(second, "LogStartButton"));
        await Until(() => (bool)Get(b, "FileLoggingActive"), "B can record despite A's error");
        await Activate(first, "Log");
        Check(ShownInRow(Field(first, "LogStartFolderError")), "Switching retains A's validation state");
        Press(Field(first, "LogFolderLink"));
        await Until(() => ShownInRow(Field(first, "LogDestinationPage")), "Back to A's folder");
        Press(Field(first, "RestoreLogDirectoryButton"));
        await Until(() => (string)Get(a, "LogDirectoryInput") == folderA &&
            (bool)Get(a, "CanStartFileLogging"), "Explicit folder recovery re-enables A");
        Set(Navigation(log), "SelectedIndex", 0);
        Press(Field(first, "LogStartButton"));
        await Until(() => (bool)Get(a, "FileLoggingActive"), "A starts in its own folder");
        Check((string)Get(a, "CurrentSerialLogPath") == Path.Combine(folderA, "capture.log") &&
            (string)Get(b, "CurrentSerialLogPath") == Path.Combine(folderB, "capture.log"),
            "Two active writers with the same file name remain in separate folders");

        await Activate(first, "Settings");
        var settings = Field(first, "SettingsForm");
        Set(Navigation(settings), "SelectedIndex", 3);
        var budget = Field(first, "LogMemoryBox");
        var original = (string)Get(a, "LogMemoryBudgetMiBText");
        await Edit(budget, "1", settings);
        await Until(() => (string)Get(budget, "Text") == original &&
            ShownInRow(Field(first, "LogMemoryErrorText")), "Invalid budget restored and explained inline");
        Check((string)Get(b, "LogMemoryBudgetMiBText") == original && (string)Get(b, "LogMemoryError") == "",
            "Invalid input is not published to another tab");
        await Edit(budget, "512", settings);
        await Until(() => (int)Get(b, "LogMemoryBudgetMiB") == 512 &&
            !ShownInRow(Field(first, "LogMemoryErrorText")), "A valid memory budget is shared");
        await Activate(second, "Settings");
        Set(Navigation(Field(second, "SettingsForm")), "SelectedIndex", 2);
        await Activate(first, "Settings");
        Check(ShownInRow(Field(first, "TerminalPage")) && ShownInRow(Field(second, "AppearancePage")),
            "Each tab remembers its own section");

        await InvokeAsync(a, "ToggleFileLoggingAsync");
        Check((bool)Get(b, "FileLoggingActive"), "Stopping A leaves B recording");
        await InvokeAsync(b, "ToggleFileLoggingAsync");
        Check((bool)Get(a, "IsConnected") && (bool)Get(b, "IsConnected"), "Both ports remain connected");
        await Activate(first, "Log");
        Set(Navigation(log), "SelectedIndex", 2);
        Set(a, "SizeRotationEnabled", true);
        var size = Field(first, "LogRotationBox");
        var originalSize = (string)Get(a, "SizeRotationMegabytesText");
        await Edit(size, "0", log);
        await Until(() => (string)Get(size, "Text") == originalSize &&
            (string)Get(a, "LogRotationError") != "", "Rejected file size restores the effective limit");
        await Edit(size, "16", log);
        await Until(() => (string)Get(a, "SizeRotationMegabytesText") == "16" &&
            (string)Get(a, "LogRotationError") == "", "Correcting file size clears the field error");
    }

    private static async Task CheckBusyFolderValidationAsync(object model, string folder)
    {
        var validator = Field(model, "_logDirectoryValidator");
        var probe = validator.GetType().GetField("_probe", Members)!;
        var original = probe.GetValue(validator);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var path = Path.Combine(folder, "unavailable");
        try
        {
            probe.SetValue(validator, (Func<string, string>)(_ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
                throw new IOException("Folder unavailable");
            }));
            var checking = (Task<bool>)Call(model, "SetLogSaveDirectoryAsync", path)!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Set(model, "IsBusy", true);
            release.Set();
            Check(!await checking, "Folder check rejected during a busy transition");
        }
        finally
        {
            release.Set();
            probe.SetValue(validator, original);
            Set(model, "IsBusy", false);
        }
        Check((string)Get(model, "LogDirectoryInput") == path && !(bool)Get(model, "CanStartFileLogging"),
            "A transient busy state does not restore the previous folder silently");
        Check(await (Task<bool>)Call(model, "SetLogSaveDirectoryAsync", folder)!, "Revalidated previous folder");
    }

    private static async Task CheckSlowLogOpenOnCloseAsync(object host, object neighbor)
    {
        var page = Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!;
        var model = Get(page, "Model");
        await Until(() => (bool)Field(page, "_isXtermReady") && (bool)Get(model, "TabReady"), "Extra tab ready");
        await ConnectMock(model);
        Call(host, "ShowSplitTools", page);
        var tools = Field(page, "InspectorTabView");
        Set(tools, "SelectedItem", Field(page, "LogTabViewItem"));
        var folder = Path.GetDirectoryName(Output)!;
        await InvokeAsync(model, "SetLogSaveDirectoryFromPickerAsync", folder);
        Check((string)Get(model, "LogSaveDirectory") == folder && ShownInRow(Field(page, "InspectorPanel")),
            "Slow file test uses the active split panel and temporary storage");
        var writer = Field(model, "_fileLogWriter");
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.GetType().GetField("_streamFactory", Members)!.SetValue(writer,
            (Func<string, FileMode, Stream>)((_, _) =>
            {
                opening.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(15));
                return new MemoryStream();
            }));
        try
        {
            var starting = InvokeAsync(model, "ToggleFileLoggingAsync");
            await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var closing = InvokeAsync(host, "CloseTabAsync", page);
            await Task.Delay(500);
            Confirm(Dialog(page));
            await Until(() => (bool)Get(model, "IsShuttingDown"), "Closing the tab during file open");
            Check(!(bool)Get(tools, "IsEnabled"), "Detached split controls disabled while closing");
            await starting.WaitAsync(TimeSpan.FromSeconds(4));
            await closing.WaitAsync(TimeSpan.FromSeconds(7));
            Check(Field(page, "_viewModel") is null && !(bool)Get(model, "FileLoggingEnabled") &&
                (bool)Get(Get(neighbor, "Model"), "IsConnected"), "Slow file open cannot keep a tab or stop a peer");
        }
        finally { release.TrySetResult(); }
    }
}

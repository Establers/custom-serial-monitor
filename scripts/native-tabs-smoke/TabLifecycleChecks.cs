using System.Collections;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckTabLifecycleAsync(object host, object window, object a, string path)
    {
        var group = Get(a, "TabGroup");
        var second = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var b = Get(second, "Model");
        await Until(() => (bool)Field(second, "_isXtermReady") && !(bool)Get(b, "IsBusy"), "Peer ready");

        Call(a, "BeginVisibleLogFilterEdit");
        Set(((IList)Get(a, "VisibleLogFilterOptions"))[0]!, "IsChecked", true);
        await InvokeAsync(a, "ApplyVisibleLogFilterEditAsync");
        var rule = ((IList)Get(b, "LogRules"))[0]!;
        Set(b, "SelectedLogRule", rule);
        var renamed = Call(rule, "Clone")!;
        Set(renamed, "Name", "FAULT renamed");
        Check((bool)Call(b, "ReplaceSelectedLogRule", renamed)!, "B renames a shared rule");
        await Until(() => (string)Get(a, "CurrentVisibleFilterText") == "FAULT renamed", "Filter follows the rule ID");

        await CheckTemplateAsync(host, window, second, a, b);
        await CheckProductAsync(host, window, a, b, path);
        Set(Field(window, "InspectorTabView"), "SelectedItem", Field(window, "ProtocolTabViewItem"));
        Set(Get(a, "Protocol"), "SelectedViewIndex", 1);
        var protocol = Get(Field(window, "ProtocolTabViewItem"), "Content");
        bool Refreshing() => (bool)Get(Field(protocol, "_timer"), "IsRunning");
        await Until(() => (bool)Get(Get(a, "Protocol"), "IsVisible") && Refreshing(), "Protocol timer active");
        Call(host, "Select", second);
        Check(!(bool)Get(Get(a, "Protocol"), "IsVisible") && !Refreshing(), "Hidden protocol stops refreshing");
        Call(host, "Select", window);
        await Until(Refreshing, "Visible protocol resumes");

        var closed = new List<WeakReference>();
        for (var i = 0; i < 12; i++) closed.AddRange(await ClosePopulatedTabAsync(host, group));
        Check((int)Get(Field(host, "_closed"), "Count") == 10, "Reopen history is bounded");
        await CheckReleasedAsync(closed, "Closed visual trees, models and log buffers are collectible");

        await CheckExitFailureAsync(host, window, a, second, group, path);
    }

    private static async Task CheckReleasedAsync(IReadOnlyList<WeakReference> closed, string message)
    {
        for (var i = 0; i < 12 && closed.Any(w => w.IsAlive); i++)
        {
            await Task.Delay(350);
            await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
        }
        Check(closed.All(w => !w.IsAlive), message);
    }

    private static async Task CheckTemplateAsync(object host, object window, object second, object a, object b)
    {
        var source = Get(a, "Modbus");
        var target = Get(b, "Modbus");
        Set(source, "UnitText", "17");
        Set(source, "AddressText", "921");
        Set(target, "UnitText", "29");
        Set(target, "AddressText", "441");
        var polling = Call(target, "CreatePollingEditorSettings")!;
        var longName = new string('W', 100);
        Set(((IList)Get(polling, "Groups"))[0]!, "Name", longName);
        Call(target, "ApplyPollingSettings", polling, null);
        object Create(string name) => Activator.CreateInstance(a.GetType().Assembly.GetType("SerialMonitor.WinUI.Models." + name)!)!;
        var commands = Create("ModbusCommandSettings");
        var command = Create("ModbusCommandDefinition");
        var step = Create("ModbusCommandStep");
        Set(step, "Value", "1");
        Set(command, "Name", "B only");
        ((IList)Get(command, "Steps")).Add(step);
        ((IList)Get(commands, "Commands")).Add(command);
        Call(target, "ApplySavedCommandSettings", commands);

        async Task Choose(object view, int index, bool valid)
        {
            Call(host, "Select", view);
            var task = InvokeAsync(view, "ShowTabSettingsAsync");
            await Task.Delay(550);
            var dialog = Dialog(view);
            var selector = Named(dialog, "TabModbusTemplate");
            var width = (double)Get(selector, "ActualWidth");
            Set(selector, "SelectedIndex", index);
            var preview = Named(dialog, "TabTemplatePreview");
            string[] Cells() => Tree(preview).Where(node => node.GetType().Name == "TextBlock")
                .Select(node => (string)Get(node, "Text")).ToArray();
            Check((bool)Get(dialog, "IsSecondaryButtonEnabled") == valid, "Only valid templates can be applied");
            if (valid)
                await Until(() => Cells().Contains("17") && Cells().Contains("921–930"), "Preview shows device and range in separate cells");
            if (index == 2)
            {
                var cells = Cells();
                Check(cells.Contains(longName) && Math.Abs((double)Get(selector, "ActualWidth") - width) < 1,
                    "Long group names do not widen the settings dialog");
                Check(cells.Contains("29") && Array.IndexOf(cells, "441–450") >= 0 &&
                    Array.IndexOf(cells, "441–450") < Array.IndexOf(cells, "921–930"), "Current range precedes incoming range");
                Check(!string.IsNullOrWhiteSpace((string)Get(Named(preview, "UnchangedSettings"), "Text")) &&
                    !cells.Contains("B only"), "Preserved commands have a summary and no replacement rows");
            }
            Press(Named(dialog, valid ? "SecondaryButton" : "CloseButton"));
            await task;
        }

        await Choose(window, 1, true);
        Set(source, "AddressText", "65536");
        await Choose(window, 1, false);
        Set(source, "AddressText", "921");
        await Choose(second, 2, true);
        Check((string)Get(target, "UnitText") == "17" && (string)Get(target, "AddressText") == "921" &&
            ((IList)Get(target, "PollingGroups")).Count == 1, "Single read range becomes a group");
        Check(((IList)Get(target, "CommandChoices")).Count == 1, "A template without commands preserves destination commands");
        Check(!(bool)Call(b, "ImportModbusTemplate", Create("ModbusTemplate"))!, "Empty template rejected");
    }

    private static async Task CheckProductAsync(object host, object window, object a, object b, string path)
    {
        var sensor = Get(a, "Sensor");
        await InvokeAsync(sensor, "InitializeLibraryAsync");
        var products = (IList)Get(sensor, "Products");
        var original = products.Cast<object>().First(x => (bool)Get(x, "IsBuiltIn"));
        var copy = Activator.CreateInstance(original.GetType(), "test-product", Get(original, "Json"), Get(original, "Definition"), false)!;
        products.Add(copy);
        Call(host, "Select", window);
        Set(Get(a, "Protocol"), "SelectedViewIndex", 4);
        Set(sensor, "SelectedProduct", copy);
        await InvokeAsync(a, "SaveProfileAsync", true);
        Set(sensor, "SelectedProduct", original);
        await InvokeAsync(a, "LoadProfileAsync");
        Check(Equals(Get(sensor, "SelectedProduct"), copy), "Reload selects the saved product in an initialized library");
        await InvokeAsync(b, "SaveProfileAsync", true);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var tabs = json.RootElement.GetProperty("SerialTabs");
        Check(tabs[0].GetProperty("SensorProductId").GetString() == "test-product", "Peer save preserves restored product");
        Check(tabs[1].GetProperty("Polling").GetProperty("Groups").GetArrayLength() == 1, "Copied group saved");
    }

    private static async Task<WeakReference[]> ClosePopulatedTabAsync(object host, object group)
    {
        var view = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var vm = Get(view, "Model");
        await Until(() => (bool)Field(view, "_isXtermReady") && !(bool)Get(vm, "IsBusy"), "Transient tab ready");
        var log = Get(vm, "Log");
        var type = vm.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogLine")!;
        var factory = type.GetMethod("Rx")!;
        var lines = Array.CreateInstance(type, 500);
        for (var i = 0; i < lines.Length; i++)
            lines.SetValue(factory.Invoke(null, [new string('p', 400), null, (long)i + 1, false, null, Type.Missing, null, null]), i);
        Call(log, "AddRange", lines);
        Check((int)Get(log, "TotalRetainedLineCount") == lines.Length, "Transient tab holds sample logs");
        WeakReference[] refs = [new(Field(view, "Root")), new(vm), new(log), new(Field(view, "XtermLogWebView"))];
        var errors = (long)Get(vm, "XtermLayoutErrorCount");
        var sync = InvokeAsync(view, "SyncXtermScrollbackSizeAsync");
        await InvokeAsync(host, "CloseTabAsync", view);
        await sync;
        Check((long)Get(vm, "XtermLayoutErrorCount") == errors,
            $"Closing a tab cancels pending layout work cleanly. {Get(vm, "LastXtermLayoutError")}");
        return refs;
    }

    private static async Task CheckExitFailureAsync(object host, object window, object a, object second, object group, string path)
    {
        var diagnostics = a.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.RuntimeDiagnostics")!;
        var report = (string)diagnostics.GetProperty("LastShutdownPath")!.GetValue(null)!;
        var third = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var c = Get(third, "Model");
        await Until(() => (bool)Field(third, "_isXtermReady"), "Third tab ready");
        Set(Get(c, "SerialTab"), "Alias", "Failed tab");
        c.GetType().GetField("_backgroundImageImportTask", Members)!.SetValue(c,
            Task.FromException(new IOException("Simulated import failure")));
        await InvokeAsync(host, "CloseTabAsync", third);
        await InvokeAsync(host, "CloseTabAsync", second);
        var shutdown = File.ReadAllText(report);
        Check(shutdown.Contains("Failed tab") && shutdown.Contains("Simulated import failure") &&
            shutdown.Contains(Get(Get(c, "SerialTab"), "Id").ToString()!), "Normal close preserves the failed tab's diagnostics");

        var blockedPath = Path.Combine(Path.GetDirectoryName(path)!, "blocked.json");
        Directory.CreateDirectory(blockedPath);
        Set(Get(a, "SerialTab"), "Alias", "Retry snapshot");
        var profiles = Get(group, "Profiles");
        Set(profiles, "DefaultProfilePath", blockedPath);
        var exit = InvokeAsync(host, "ShutdownWindowAsync");
        await Until(() => Get(group, "ExitSaveError") is not null, "Exit save failed as intended");
        await Task.Delay(500);
        var alert = Dialog(window);
        Check(!(bool)Field(host, "_allowClose") && (bool)Get(group, "CanRetryExitSave"), "Close waits for the user's decision");
        Set(profiles, "DefaultProfilePath", path);
        Confirm(alert);
        await exit;
        using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
        Check((bool)Field(host, "_allowClose") && Get(group, "ExitSaveError") is null &&
            saved.RootElement.GetProperty("SerialTabs")[0].GetProperty("Alias").GetString() == "Retry snapshot",
            "Retry saves the pending snapshot before closing");
    }
}

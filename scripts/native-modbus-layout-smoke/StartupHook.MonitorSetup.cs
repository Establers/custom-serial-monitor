using System.Collections;
using System.Reflection;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckMonitorSetup(object main, string suffix)
    {
        S(P(main, "Protocol")!, "SelectedViewIndex", 2);
        var monitor = P(main, "Modbus")!;
        var polling = PollingSettings();
        var groups = (IList)P(polling, "Groups")!;
        while (groups.Count > 2) groups.RemoveAt(groups.Count - 1);
        S(groups[0]!, "Name", "온도 · 습도");
        S(groups[1]!, "Name", "장치 상태");
        S(groups[1]!, "Enabled", false);
        for (var i = 0; i < groups.Count; i++)
        {
            var target = P(groups[i]!, "Settings")!;
            S(target, "UnitId", 7);
            S(target, "Address", i == 0 ? 32 : 64);
            S(target, "Quantity", 2);
            S(target, "IntervalMs", 500);
            S(target, "TimeoutMs", 1000);
            var items = (IList)P(target, "Items")!;
            while (items.Count > 1) items.RemoveAt(1);
            S(items[0]!, "Address", P(target, "Address"));
            S(items[0]!, "Name", i == 0 ? "온도" : "상태");
        }
        Call(monitor, "ApplySavedPollingSettings", polling);
        var commands = JsonSerializer.Deserialize(File.ReadAllText(Environment.GetEnvironmentVariable("SERIAL_MODBUS_LAYOUT_COMMANDS")!),
            FindType("SerialMonitor.WinUI.Models.ModbusCommandSettings"))!;
        var list = (IList)P(commands, "Commands")!;
        while (list.Count > 1) list.RemoveAt(1);
        S(commands, "SelectedCommandId", P(list[0]!, "Id"));
        Call(monitor, "ApplySavedCommandSettings", commands);
        S(main, "SelectedBaudRate", 19200);
        var view = New("SerialMonitor.WinUI.Views.ModbusRtuView");
        await View(view, "setup-groups" + suffix, monitor);
        var flyout = Field(view, "SettingsFlyout");
        Call(flyout, "ShowAt", Field(view, "SettingsButton"));
        await Task.Delay(400);
        var content = P(flyout, "Content")!;
        var export = Tree(content).FirstOrDefault(e => P(e, "Name") as string == "ExportSetupButton");
        if (export is null || !Visible(export))
            throw new InvalidOperationException("Read settings has no way to export the current Modbus setup.");

        var file = Path.Combine(Path.GetDirectoryName(Output)!, "modbus-rtu" + suffix + ".json");
        Func<nint, bool, Task<string?>> pick = (_, _) => Task.FromResult<string?>(file);
        view.GetType().GetProperty("PickSetupFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, pick);
        S(monitor, "QuantityText", "126");
        await Settle(content);
        if (!Tree(content).Any(e => Visible(e) && P(e, "Text") is string s && s.Contains("125")))
            Issue("the read limit is missing while editing an invalid range");
        await CaptureFlyoutSurface(content, "setup-invalid" + suffix);
        S(monitor, "QuantityText", "2");
        await Settle(content);
        InvokeDefinitionButton(export);
        await ReviewSetup("setup-export" + suffix, apply: true);
        for (var i = 0; i < 100 && !File.Exists(file); i++) await Task.Delay(30);
        if (!File.Exists(file)) throw new InvalidOperationException("The export did not create the setup file.");
        Call(monitor, "ApplySettings", New("SerialMonitor.WinUI.Models.ModbusMonitorSettings"));
        Call(monitor, "ApplySavedCommandSettings", New("SerialMonitor.WinUI.Models.ModbusCommandSettings"));
        S(main, "SelectedBaudRate", 115200);
        await Settle(view);
        var import = Field(view, "EmptyImportButton");
        if (!Visible(import)) Issue("the initial view has no import shortcut");
        InvokeDefinitionButton(import);
        await ReviewSetup("setup-cancel" + suffix, apply: false);
        if (P(monitor, "UnitText") as string != "1" || N(main, "SelectedBaudRate") != 115200)
            Issue("cancel changed the device or connection settings");
        InvokeDefinitionButton(import);
        await ReviewSetup("setup-import" + suffix, apply: true, includeLine: true);
        if (P(monitor, "UnitText") as string != "7" || N(monitor, "EnabledGroupCount") != 1 ||
            N(P(monitor, "PollingGroups")!, "Count") != 2 || N(P(monitor, "CommandChoices")!, "Count") != 1 ||
            N(main, "SelectedBaudRate") != 19200 || P(main, "IsConnected") is true)
            Issue("applying the preview failed to restore the offline setup");
        await Probe(view, "setup-applied" + suffix);
    }

    private static async Task ReviewSetup(string name, bool apply, bool includeLine = false)
    {
        var popups = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object? surface = null;
        for (var i = 0; i < 120 && surface is null; i++)
        {
            await Task.Delay(30);
            var open = (IEnumerable)popups.Invoke(null, [P(Root, "XamlRoot")])!;
            surface = open.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                .FirstOrDefault(e => P(e, "Name") as string == "BackgroundElement" &&
                    Tree(e).Any(c => P(c, "Name") as string == "IncludeCommands"));
        }
        if (surface is null) throw new InvalidOperationException("Missing setup preview " + name);
        await Settle(surface);
        object Named(string id) => Tree(surface).Single(e => P(e, "Name") as string == id);
        if (includeLine)
        {
            var line = Named("IncludeLine");
            if (!Visible(line) || P(line, "IsChecked") is true) Issue("serial changes must be opt-in");
            S(line, "IsChecked", true);
        }
        await Probe(surface, name);
        var text = string.Join(" ", Tree(surface).Where(Visible).Select(e => P(e, "Text") as string));
        if (!text.Contains("ID 7") || !text.Contains("32–33") || !text.Contains("4096"))
            Issue("read ranges or the independent write target are missing from the preview");
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
            await CaptureElement(surface, name);
        InvokeDefinitionButton(Named(apply ? "PrimaryButton" : "CloseButton"));
        await Task.Delay(500);
    }
}

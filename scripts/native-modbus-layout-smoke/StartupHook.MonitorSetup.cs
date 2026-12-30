using System.Collections;
using System.Reflection;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckMonitorSetup(object main, string suffix)
    {
        // View copies the host dimensions once. Wait for the first real layout
        // instead of pinning a new control to 0 × 0 during cold startup.
        for (var i = 0; i < 80 && (N(Root, "ActualWidth") < 1 || N(Root, "ActualHeight") < 1); i++)
            await Settle(Root);
        if (N(Root, "ActualWidth") < 1 || N(Root, "ActualHeight") < 1)
            throw new InvalidOperationException("No usable host viewport for Modbus settings.");
        var protocol = P(main, "Protocol")!;
        S(protocol, "SelectedViewIndex", 1);
        var panel = New("SerialMonitor.WinUI.Views.ProtocolView");
        await View(panel, "setup-monitor" + suffix, protocol);
        var toolbar = Field(panel, "ProtocolToolbar");
        for (var i = 0; i < 80 && N(toolbar, "ActualWidth") < 1; i++) await Settle(panel);
        if (!Visible(toolbar)) throw new InvalidOperationException("Monitoring toolbar did not load.");
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
        {
            var header = P(toolbar, "Parent")!;
            S(header, "Background", New("Microsoft.UI.Xaml.Media.SolidColorBrush", Windows.UI.Color.FromArgb(255, 32, 32, 32)));
            await Settle(header);
            await CaptureElement(header, "setup-toolbar" + suffix);
        }
        var load = (Task)Call(protocol, "LoadMonitorCatalogAsync")!;
        await load;
        var product = ((IEnumerable)P(P(load, "Result")!, "Items")!).Cast<object>().First(p => P(p, "Id") as string == "ee071");
        Call(protocol, "AssignMonitorProduct", 7, product);
        Call(protocol, "AssignMonitorProduct", 12, product);
        var sensor = P(main, "Sensor")!;
        await (Task)Call(sensor, "InitializeLibraryAsync")!;
        await (Task)Call(sensor, "LoadExampleAsync")!;
        S(sensor, "TestModeIndex", 0);
        S(sensor, "TestDelayText", "350");
        S(protocol, "SelectedViewIndex", 2);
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
        await Settle(panel);
        var view = Tree(panel).First(e => e.GetType().Name == "ModbusRtuView");
        await Probe(view, "setup-groups" + suffix);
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
        InvokeDefinitionButton(export);
        await ReviewSetup("setup-excluded" + suffix, apply: false, invalid: true);
        if (P(monitor, "QuantityText") as string != "126" || File.Exists(file))
            Issue("preview changed the draft or exported the invalid range");
        S(monitor, "QuantityText", "2");
        Call(flyout, "ShowAt", Field(view, "SettingsButton"));
        await Task.Delay(400);
        await Settle(content);
        InvokeDefinitionButton(export);
        await ReviewSetup("setup-export" + suffix, apply: true);
        using var document = await ReadSetupExportAsync(file);
        if (!document.RootElement.TryGetProperty("Products", out var products) || products.GetArrayLength() != 1 ||
            products[0].GetProperty("UnitIds").GetArrayLength() != 2)
            throw new InvalidOperationException("The exported setup does not carry the product and both device IDs.");
        if (!products[0].TryGetProperty("Simulator", out var simulation) ||
            simulation.GetProperty("ExtraDelayMs").GetInt32() != 350)
            throw new InvalidOperationException("The shared product lost the simulator role and response test.");
        S(sensor, "SelectedProduct", null);
        S(sensor, "TestModeIndex", 2);
        Call(protocol, "RemoveMonitorProduct", 7);
        Call(protocol, "RemoveMonitorProduct", 12);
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
        // The disposable views share a test model. Detach the old bindings before
        // using it on a fresh monitoring surface, including the independent flyout.
        S(Field(view, "SettingsEditorRoot"), "DataContext", null);
        S(panel, "DataContext", null);
        await Settle(panel);
        S(protocol, "SelectedViewIndex", 1);
        panel = New("SerialMonitor.WinUI.Views.ProtocolView");
        await View(panel, "setup-new-monitor" + suffix, protocol);
        view = Field(panel, "MonitorView");
        view.GetType().GetProperty("PickSetupFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, pick);
        var share = Field(panel, "SetupButton");
        if (!Visible(share)) Issue("no shared settings entry in monitoring");
        await InvokeSetupAction(panel, "ImportSetup", suffix);
        await ReviewSetup("setup-one-device" + suffix, apply: true, deviceOnly: true);
        var links = (IDictionary?)Call(protocol, "GetMonitorProducts");
        if (P(sensor, "SelectedProduct") is not null || N(sensor, "TestModeIndex") != 2 ||
            links?.Count != 1 || !links.Contains(7) || N(protocol, "SelectedViewIndex") != 1 ||
            P(monitor, "UnitText") as string != "1" || N(P(monitor, "CommandChoices")!, "Count") != 0 ||
            N(main, "SelectedBaudRate") != 115200)
            Issue("selecting one device changed another part of the tab");
        S(protocol, "SelectedViewIndex", 4);
        await Settle(panel);
        await InvokeSetupAction(panel, "ImportSetup");
        await ReviewSetup("setup-simulator" + suffix, apply: true);
        if (P(sensor, "SelectedProduct") is not { } selected || P(selected, "Id") as string != "ee071" ||
            N(sensor, "TestModeIndex") != 0 || P(sensor, "TestDelayText") as string != "350" ||
            P(sensor, "IsBusy") is true || P(sensor, "LiveSession") is not null || P(sensor, "CanCancelTest") is true ||
            N(protocol, "SelectedViewIndex") != 4 || ((IDictionary?)Call(protocol, "GetMonitorProducts"))?.Count != 1 ||
            P(monitor, "UnitText") as string != "1" || N(main, "SelectedBaudRate") != 115200)
            Issue("simulator-only import changed another role or armed a response");
        S(protocol, "SelectedViewIndex", 2);
        await Settle(view);
        InvokeDefinitionButton(Field(view, "EmptyImportButton"));
        await ReviewSetup("setup-import" + suffix, apply: true, includeLine: true);
        if (P(monitor, "UnitText") as string != "7" || N(monitor, "EnabledGroupCount") != 1 ||
            N(P(monitor, "PollingGroups")!, "Count") != 2 || N(P(monitor, "CommandChoices")!, "Count") != 1 ||
            ((IDictionary?)Call(protocol, "GetMonitorProducts"))?.Count != 2 ||
            N(main, "SelectedBaudRate") != 19200 || P(main, "IsConnected") is true)
            Issue("applying the preview failed to restore the offline setup");
        await Probe(view, "setup-applied" + suffix);
        // A stopped, purely in-memory simulator with one changed measurement.
        S(protocol, "SelectedViewIndex", 4);
        var engine = New("SerialMonitor.Core.Modbus.ModbusSensorEngine", P(P(sensor, "SelectedProduct")!, "Definition"));
        Call(engine, "SetPointValue", 0, "35");
        var session = New("SerialMonitor.WinUI.Services.ModbusSensorSession");
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        session.GetType().GetMethod("Start", privateInstance)!.Invoke(session, [Call(engine, "GetSnapshot")]);
        session.GetType().GetMethod("Complete", privateInstance)!.Invoke(session, null);
        sensor.GetType().GetField("_liveSession", privateInstance)!.SetValue(sensor, session);
        sensor.GetType().GetField("_hasRun", privateInstance)!.SetValue(sensor, true);
        Call(sensor, "Refresh");
        await Settle(panel);
        file = Path.Combine(Path.GetDirectoryName(Output)!, "stopped-values" + suffix + ".json");
        await InvokeSetupAction(panel, "ExportSetup");
        await ReviewSetup("setup-stopped" + suffix, apply: true);
        using var copied = await ReadSetupExportAsync(file);
        var copies = copied.RootElement.GetProperty("Products").EnumerateArray().ToArray();
        var fixture = copies.Single(p => p.TryGetProperty("Simulator", out _));
        if (fixture.GetProperty("Definition").GetProperty("points")[0].GetProperty("initialValue").GetString() != "35" ||
            fixture.GetProperty("UnitIds").GetArrayLength() != 0 ||
            copies.Single(p => !p.TryGetProperty("Simulator", out _)).GetProperty("Definition").GetProperty("points")[0].GetProperty("initialValue").GetString() != "25.5")
            Issue("stopped values changed the linked product or were not used for the simulator copy");
        S(panel, "DataContext", null);
        await Settle(panel);
    }

    private static async Task InvokeSetupAction(object panel, string action, string? suffix = null)
    {
        var button = Field(panel, "SetupButton");
        var menu = Field(panel, "SetupMenu");
        if (P(button, "Content") is not string label || string.IsNullOrWhiteSpace(label) || menu.GetType().Name != "MenuFlyout")
            throw new InvalidOperationException("Setup sharing should use the same text button and native menu as product management.");
        var selector = Field(panel, "PresentationSelector");
        if (!Visible(button) || N(button, "ActualHeight") != N(selector, "ActualHeight") ||
            N(button, "FontSize") != N(Field(panel, "DeviceDefinitionsButton"), "FontSize"))
            Issue("setup sharing does not align with the role selector and toolbar buttons");

        InvokeDefinitionButton(button);
        var items = ((IEnumerable)P(menu, "Items")!).Cast<object>().ToArray();
        if (items.Length != 2 || items.Any(item => item.GetType().Name != "MenuFlyoutItem" ||
            string.IsNullOrWhiteSpace(P(item, "Text") as string)))
            throw new InvalidOperationException("Setup sharing needs exactly two labeled menu items.");
        var popups = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object? presenter = null;
        for (var i = 0; i < 80 && presenter is null; i++)
        {
            await Task.Delay(25);
            var open = (IEnumerable)popups.Invoke(null, [P(panel, "XamlRoot")])!;
            presenter = open.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                .FirstOrDefault(e => e.GetType().Name == "MenuFlyoutPresenter" && Visible(e) && Tree(e).Contains(items[0]));
        }
        if (presenter is null) throw new InvalidOperationException("No visible setup menu.");
        await Settle(presenter);
        if (items.Any(item => !Visible(item) || N(item, "ActualHeight") != 24 || N(item, "FontSize") != 13))
            Issue("setup items must use the common 24 DIP menu rows and 13 DIP text");
        if (suffix is not null)
        {
            await Probe(presenter, "setup-menu" + suffix);
            if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
                await CaptureElement(presenter, "setup-menu" + suffix);
        }
        var item = Field(panel, action);
        Call(New("Microsoft.UI.Xaml.Automation.Peers.MenuFlyoutItemAutomationPeer", item), "Invoke");
    }

    private static async Task<JsonDocument> ReadSetupExportAsync(string path)
    {
        // Windows can report the final name before the rename handle is released.
        for (var i = 0; ; i++)
        {
            try { return JsonDocument.Parse(await File.ReadAllTextAsync(path)); }
            catch (IOException ex) when (i < 100 && (ex.HResult & 0xFFFF) is 2 or 32 or 33) { await Task.Delay(30); }
        }
    }

    private static async Task ReviewSetup(string name, bool apply, bool includeLine = false, bool deviceOnly = false, bool invalid = false)
    {
        var popups = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object? surface = null;
        for (var i = 0; i < 120 && surface is null; i++)
        {
            await Task.Delay(30);
            var open = (IEnumerable)popups.Invoke(null, [P(Root, "XamlRoot")])!;
            surface = open.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                .FirstOrDefault(e => P(e, "Name") as string == "BackgroundElement" &&
                    (invalid || Tree(e).Any(c => P(c, "Name") as string == "ToggleAll")));
        }
        if (surface is null) throw new InvalidOperationException("Missing setup preview " + name);
        await Settle(surface);
        object Named(string id) => Tree(surface).Single(e => P(e, "Name") as string == id);
        object Section(string key) => Tree(surface).Single(e => e.GetType().Name == "CheckBox" && P(e, "Tag") as string == key);
        void Toggle(object box) => Call(New("Microsoft.UI.Xaml.Automation.Peers.CheckBoxAutomationPeer", box), "Toggle");
        if (includeLine || deviceOnly)
        {
            if (P(Section("Line"), "IsChecked") is true || P(Section("Commands"), "IsChecked") is true)
                Issue("serial changes and writes must be opt-in");
            if (!deviceOnly)
            {
                InvokeDefinitionButton(Named("ToggleAll"));
                await Settle(surface);
            }
            if (deviceOnly)
            {
                InvokeDefinitionButton(Named("ClearAll"));
                await Settle(surface);
                if (P(Named("PrimaryButton"), "IsEnabled") is true) Issue("empty selection must disable Apply");
                Toggle(Tree(surface).Single(e => e.GetType().Name == "CheckBox" &&
                    P(e, "DataContext") is { } row && P(row, "Key") as string == "7"));
                await Settle(surface);
                if (P(Section("Products"), "IsChecked") is not null) Issue("partial product selection not shown");
                Toggle(Section("Reads"));
                await Settle(surface);
                if (P(Section("Reads"), "IsChecked") is not true) Issue("section did not select all its rows");
                Toggle(Section("Reads"));
                await Settle(surface);
                if (P(Section("Reads"), "IsChecked") is not false) Issue("section did not clear its rows");
            }
        }
        if (name.StartsWith("setup-stopped"))
        {
            var option = Named("UseLastValues");
            if (!Visible(option) || P(option, "IsChecked") is true) Issue("last-value export must be visible and opt-in");
            Toggle(option);
            await Settle(surface);
        }
        if (name.StartsWith("setup-simulator") && (P(Section("Simulator"), "IsChecked") is not true ||
            P(Section("Products"), "IsChecked") is not false || P(Section("Reads"), "IsChecked") is not false))
            Issue("simulator role should default to its own setup only");
        await Probe(surface, name);
        var text = string.Join(" ", Tree(surface).Where(Visible).Select(e => P(e, "Text") as string));
        if (invalid)
        {
            if (!text.Contains("125") || !text.Contains("64–65") || text.Contains("32–33") ||
                !text.Contains("4096") || !text.Contains("ID 247") ||
                !Tree(surface).Any(c => P(c, "Name") as string == "ToggleAll"))
                Issue("invalid input must show the limit and leave the other sections available");
        }
        else if (!text.Contains("ID 7") || !text.Contains("32–33") || !text.Contains("4096"))
            Issue("read ranges or the independent write target are missing from the preview");
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
            await CaptureElement(surface, name);
        InvokeDefinitionButton(Named(apply ? "PrimaryButton" : "CloseButton"));
        await Task.Delay(500);
    }
}

using System.Collections;
using System.Reflection;
using Windows.Foundation;

public static partial class StartupHook
{
    private static async Task CheckModbusDefinitions(string suffix, object startupModel)
    {
        var analyzer = New("SerialMonitor.Core.Protocols.ModbusRtuAnalyzer", 10000, 16L * 1024 * 1024, 4L * 1024 * 1024);
        try
        {
            var library = New("SerialMonitor.WinUI.Services.ModbusDeviceLibrary", Path.Combine(Path.GetDirectoryName(Output)!, "products" + suffix),
                Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
            var model = New("SerialMonitor.WinUI.ViewModels.ProtocolViewModel", analyzer, library);
            S(model, "Modbus", P(startupModel, "Modbus"));
            S(model, "SelectedViewIndex", 1);
            var view = New("SerialMonitor.WinUI.Views.ProtocolView");
            await View(view, "definitions-narrow" + suffix, model);
            if (Visible(Field(view, "DeviceDefinitionsSlot")) || !Visible(Field(view, "PacketOverflowButton")))
                Issue("the narrow toolbar must place device definitions in the overflow");
            if (N(Root, "ActualWidth") >= 940)
            {
                S(view, "Width", N(Root, "ActualWidth"));
                await Probe(view, "definitions-wide" + suffix);
                if (!Visible(Field(view, "DeviceDefinitionsButton"))) Issue("device definitions are missing from the wide toolbar");
            }

            var dialog = New("SerialMonitor.WinUI.Views.ModbusMonitorDefinitionsDialog", model);
            S(dialog, "XamlRoot", P(Root, "XamlRoot"));
            var operation = (IAsyncInfo)Call(dialog, "ShowAsync")!;
            try
            {
                var apply = Field(dialog, "AssignButton");
                for (var i = 0; i < 100 && P(apply, "IsEnabled") is not true; i++) await Task.Delay(20);
                if (P(apply, "IsEnabled") is not true) throw new InvalidOperationException("The built-in Modbus definition did not load.");
                if (Visible(Field(dialog, "AssignmentsPanel"))) Issue("an empty linked-device panel takes up space");
                await CheckDefinitionAuthoringGuide(dialog, suffix);
                InvokeDefinitionButton(apply);
                await Probe(dialog, "definitions-dialog" + suffix);
                if (!((IEnumerable)Call(model, "GetMonitorProductRows")!).Cast<object>().Any(row => P(row, "UnitId") is 247))
                    Issue("Apply did not assign the built-in definition to device 247");
                await CaptureDialog(dialog, "definitions-dialog" + suffix);

                Func<nint, Task<string?>> pick = _ => Task.FromResult<string?>(Path.Combine(AppContext.BaseDirectory, "docs", "modbus_register_template.tsv"));
                dialog.GetType().GetProperty("PickFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, pick);
                InvokeDefinitionButton(Field(dialog, "ImportButton"));
                for (var i = 0; i < 150 && P(Field(dialog, "Preview"), "IsExpanded") is not true; i++) await Task.Delay(20);
                if (P(Field(dialog, "ProductSource"), "Text")?.ToString() != "modbus_register_template.tsv" ||
                    N(P(Field(dialog, "PointList"), "Items")!, "Count") != 4 ||
                    ((IEnumerable)Call(model, "GetMonitorProductRows")!).Cast<object>().Count() != 1)
                    Issue("import must preview four points without linking the template");
                S(Field(dialog, "UnitIdBox"), "Text", "1");
                await Probe(dialog, "definitions-import" + suffix);
                InvokeDefinitionButton(apply);
            }
            finally
            {
                Call(dialog, "Hide");
                for (var i = 0; i < 50 && operation.Status == AsyncStatus.Started; i++) await Task.Delay(20);
            }

            var direction = Enum.Parse(FindType("SerialMonitor.Core.Protocols.ProtocolDirection"), "Rx");
            var timing = Activator.CreateInstance(FindType("SerialMonitor.Core.Protocols.ProtocolInputTiming"));
            var time = DateTimeOffset.UtcNow;
            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("F70300270003A156")), direction, 1L, time, timing);
            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("F7030609F61E6E1388ACFE")), direction, 1L, time.AddMilliseconds(5), timing);
            var list = Field(view, "PacketList");
            for (var i = 0; i < 100 && N(P(list, "Items")!, "Count") < 2; i++)
            {
                Call(model, "Refresh", false);
                await Task.Delay(20);
            }
            S(list, "SelectedIndex", 1);
            await Probe(view, "definitions-response" + suffix);
            var values = Field(view, "DeviceValueList");
            var elements = Tree(values).ToArray();
            var lastValue = elements.FirstOrDefault(element => P(element, "Text")?.ToString() == "50 %RH");
            if (!Visible(values) || N(P(values, "Items")!, "Count") != 3 || lastValue is null ||
                !elements.Any(element => P(element, "Text")?.ToString() == "25.5 °C"))
                Issue("the matched EE071 response did not render the expected three scaled readings");
            else
            {
                var panel = Field(view, "DetailsPanel");
                var transform = Call(lastValue, "TransformToVisual", panel)!;
                var bounds = (Rect)Call(transform, "TransformBounds", new Rect(0, 0, N(lastValue, "ActualWidth"), N(lastValue, "ActualHeight")))!;
                if (bounds.Bottom > N(panel, "ActualHeight")) Issue("the readings are clipped below the packet details viewport");
            }
            if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
                await CaptureElement(view, "definitions-response" + suffix);

            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("010300100002C5CE")), direction, 1L, time.AddMilliseconds(20), timing);
            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("010304FFE70031BBC4")), direction, 1L, time.AddMilliseconds(25), timing);
            for (var i = 0; i < 100 && N(P(list, "Items")!, "Count") < 4; i++)
            {
                Call(model, "Refresh", false);
                await Task.Delay(20);
            }
            S(list, "SelectedIndex", 3);
            await Probe(view, "definitions-bits" + suffix);
            if (!Tree(values).Any(element => P(element, "Text")?.ToString() == "b0 운전=1 · b1 고장=0 · b4–6 모드=3" && Visible(element)))
                Issue("imported bit field values are missing from the selected response");
        }
        finally { await (ValueTask)Call(analyzer, "DisposeAsync")!; }
    }

    private static Task CheckDefinitionAuthoringGuide(object dialog, string suffix) =>
        Flyout(dialog, "GuideFlyout", "GuideButton", "definitions-guide" + suffix, async content =>
        {
            string? copied = null;
            Func<string, CancellationToken, Task> capture = (text, _) => { copied = text; return Task.CompletedTask; };
            dialog.GetType().GetProperty("CopyTextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, capture);
            foreach (var (button, file) in new[]
            {
                ("CopyTableButton", "modbus_register_template.tsv"),
                ("CopyExampleButton", "modbus_sensor_example.json"), ("CopyGuideButton", "modbus_sensor_authoring.md")
            })
            {
                copied = null;
                InvokeDefinitionButton(Field(dialog, button));
                for (var i = 0; i < 100 && copied is null; i++) await Task.Delay(20);
                var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", file));
                if (copied != expected || !Visible(Field(dialog, "GuideFeedback")))
                    Issue($"{button} failed to copy the bundled authoring file and show feedback");
                if (copied is not null && button == "CopyExampleButton")
                    FindType("SerialMonitor.Core.Modbus.ModbusSensorDefinition").GetMethod("Parse")!.Invoke(null, [copied]);
            }
            if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
                await CaptureElement(content, "definitions-guide" + suffix);
        });

    private static void InvokeDefinitionButton(object button)
    {
        var peer = New("Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer", button);
        var invoke = Call(peer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "Invoke"))!;
        FindType("Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider").GetMethod("Invoke")!.Invoke(invoke, null);
    }
}

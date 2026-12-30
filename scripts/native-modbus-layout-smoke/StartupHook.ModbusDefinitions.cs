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
                var export = Tree(dialog).FirstOrDefault(e => P(e, "Name") as string == "ExportDeviceButton");
                if (export is null || !Visible(export))
                    throw new InvalidOperationException("The monitor cannot share a linked device definition.");
                var picker = Field(dialog, "ProductPicker");
                var originalWidth = N(picker, "ActualWidth");
                var links = Field(dialog, "AssignmentList");
                var remove = Field(dialog, "RemoveButton");
                S(Field(dialog, "UnitIdBox"), "Text", "23");
                await Settle(dialog);
                if (P(links, "SelectedItem") is not null || P(remove, "IsEnabled") is true || P(export, "IsEnabled") is true)
                    Issue("editing the ID must clear the previous unlink target");
                S(links, "SelectedIndex", 0);
                await Settle(dialog);
                if (P(Field(dialog, "UnitIdBox"), "Text")?.ToString() != "247" || P(remove, "IsEnabled") is not true)
                    Issue("selecting an existing link must restore its ID and enable unlink");

                var file = Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_example.json");
                Func<nint, Task<string?>> pick = _ => Task.FromResult<string?>(file);
                dialog.GetType().GetProperty("PickFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, pick);
                InvokeDefinitionButton(Field(dialog, "ImportButton"));
                for (var i = 0; i < 150 && P(Field(dialog, "Preview"), "IsExpanded") is not true; i++) await Task.Delay(20);
                if (P(Field(dialog, "ProductSource"), "Text")?.ToString() != "가상 예제. 실제 제품 주소로 사용하지 마세요." ||
                    N(P(Field(dialog, "PointList"), "Items")!, "Count") != 4 ||
                    ((IEnumerable)Call(model, "GetMonitorProductRows")!).Cast<object>().Count() != 1)
                    Issue("JSON import must preview four points without linking the example");
                if (P(links, "SelectedItem") is not null || P(remove, "IsEnabled") is true)
                    Issue("importing a new product must clear the previous unlink target");
                S(Field(dialog, "UnitIdBox"), "Text", "1");
                await Probe(dialog, "definitions-import" + suffix);
                await CaptureDialog(dialog, "definitions-import" + suffix);
                InvokeDefinitionButton(apply);
                await Settle(dialog);

                var guide = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_authoring.md"));
                file = Path.Combine(Path.GetDirectoryName(Output)!, "sensor" + suffix + ".json");
                await File.WriteAllTextAsync(file, guide.Split("```json")[1].Split("```")[0]);
                InvokeDefinitionButton(Field(dialog, "ImportButton"));
                for (var i = 0; i < 150 && N(P(Field(dialog, "PointList"), "Items")!, "Count") != 2; i++) await Task.Delay(20);
                if (N(P(Field(dialog, "PointList"), "Items")!, "Count") != 2 ||
                    ((IEnumerable)Call(model, "GetMonitorProductRows")!).Cast<object>().Count() != 2)
                    Issue("importing the AI example file must preview two points and keep existing links");
                S(Field(dialog, "UnitIdBox"), "Text", "2");
                await Probe(dialog, "definitions-agent-file" + suffix);
                if (Math.Abs(N(picker, "ActualWidth") - originalWidth) > 1)
                    Issue("choosing a different product shifted the form width");
                var points = Field(dialog, "PointList");
                CheckPreviewColumns(Field(dialog, "PointHeader"), points, "Address", "Name", "Format");
                if (!Tree(points).Any(e => Visible(e) && P(e, "Text")?.ToString() == "b0 운전 · b4–6 모드"))
                    Issue("bit field labels are missing in the address preview");
                await CaptureDialog(dialog, "definitions-agent-file" + suffix);
                InvokeDefinitionButton(apply);
                await Settle(dialog);
                var exportedFile = Path.Combine(Path.GetDirectoryName(Output)!, "device" + suffix + ".json");
                Func<nint, int, Task<string?>> save = (_, id) => Task.FromResult(id == 2 ? exportedFile : null);
                dialog.GetType().GetProperty("PickExportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, save);
                InvokeDefinitionButton(export);
                for (var i = 0; i < 100 && !File.Exists(exportedFile); i++) await Task.Delay(25);
                using var saved = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(exportedFile));
                if (saved.RootElement.GetProperty("unitId").GetInt32() != 2 ||
                    saved.RootElement.GetProperty("points").GetArrayLength() != 2 ||
                    saved.RootElement.GetProperty("readExamples").GetArrayLength() != 1 ||
                    N(P(P(picker, "SelectedItem")!, "Definition")!, "UnitId") == 2)
                    Issue("export must use the linked ID while preserving the product and manual examples");
            }
            finally
            {
                Call(dialog, "Hide");
                for (var i = 0; i < 50 && operation.Status == AsyncStatus.Started; i++) await Task.Delay(20);
            }

            var direction = Enum.Parse(FindType("SerialMonitor.Core.Protocols.ProtocolDirection"), "Rx");
            var timing = Activator.CreateInstance(FindType("SerialMonitor.Core.Protocols.ProtocolInputTiming"));
            var time = DateTimeOffset.UtcNow;
            // The first request and response arrive in one host read, the second pair in two.
            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("F70300270003A156F7030609F61E6E1388ACFE")), direction, 1L, time, timing);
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

            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("010300000002C40B")), direction, 1L, time.AddMilliseconds(20), timing);
            Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString("010304FFE701F47A07")), direction, 1L, time.AddMilliseconds(25), timing);
            for (var i = 0; i < 100 && N(P(list, "Items")!, "Count") < 4; i++)
            {
                Call(model, "Refresh", false);
                await Task.Delay(20);
            }
            S(list, "SelectedIndex", 3);
            await Probe(view, "definitions-json" + suffix);
            var rows = Tree(list).Where(e => Visible(e) && e.GetType().Name == "TextBlock").ToArray();
            foreach (var label in new[] { "요청 #1", "응답 #1 · 동시 수신", "요청 #3", "응답 #3 · 5 ms" })
                if (!rows.Any(e => P(e,"Text")?.ToString() == label && P(e,"IsTextTrimmed") is not true))
                    Issue("missing or truncated Modbus exchange: " + label);
            if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
                await CaptureElement(view, "definitions-exchanges" + suffix);
            if (!Tree(values).Any(element => P(element, "Text")?.ToString() == "-2.5 °C" && Visible(element)) ||
                !Tree(values).Any(element => P(element, "Text")?.ToString() == "50 %" && Visible(element)))
                Issue("the JSON example must decode both received measurements");

            var samples = new[] { "020300000002C438", "02030400FA003128D6", "020300000002C438", "020304FFE70032C8C5" };
            for (var i = 0; i < samples.Length; i++)
                Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(Convert.FromHexString(samples[i])), direction, 1L, time.AddMilliseconds(40 + i * 5), timing);
            for (var i = 0; i < 100 && N(P(list, "Items")!, "Count") < 8; i++)
            {
                Call(model, "Refresh", false);
                await Task.Delay(20);
            }
            S(list, "SelectedIndex", 7);
            await Probe(view, "definitions-bits" + suffix);
            if (!Tree(values).Any(element => P(element, "Text")?.ToString() == "b0 운전=0 · b4–6 모드=3" && Visible(element)))
                Issue("bit fields from the AI example file are missing from the selected response");
            if (!Visible(Field(view, "ReviewButton"))) Issue("the comparison action is missing for a matched read");
            await CheckReadReview(model, suffix);
            await CheckProductGroups(library, suffix);
        }
        finally { await (ValueTask)Call(analyzer, "DisposeAsync")!; }
    }

    private static async Task CheckReadReview(object model, string suffix)
    {
        var dialog = New("SerialMonitor.WinUI.Views.ModbusReadReviewDialog", model);
        S(dialog, "XamlRoot", P(Root, "XamlRoot"));
        var operation = (IAsyncInfo)Call(dialog, "ShowAsync")!;
        try
        {
            var changes = Field(dialog, "ChangesList");
            for (var i = 0; i < 100 && N(P(changes, "Items")!, "Count") == 0; i++) await Task.Delay(20);
            await Probe(dialog, "definitions-review" + suffix);
            await CaptureDialog(dialog, "definitions-review" + suffix);
            var comparison = Field(dialog, "ComparisonList");
            CheckPreviewColumns(Field(dialog, "ComparisonHeader"), comparison, "ExampleValue", "ReceivedValue");
            if (!Visible(comparison) || N(P(comparison, "Items")!, "Count") != 2 ||
                !Tree(comparison).Any(e => P(e, "Text")?.ToString()?.Contains("-2.5 °C") == true) ||
                N(P(changes, "Items")!, "Count") != 1 ||
                !Tree(changes).Any(e => P(e, "Text")?.ToString()?.Contains("운전 · 1 → 0") == true))
                Issue("the matching example and changed bit must render automatically");
            S(Field(dialog, "ExampleEditor"), "IsExpanded", true);
            await Task.Delay(350);
            await Probe(dialog, "definitions-review-input" + suffix);
            await CaptureDialog(dialog, "definitions-review-input" + suffix);
            S(Field(dialog, "ResponseBox"), "Text", "0103");
            InvokeDefinitionButton(Field(dialog, "CompareButton"));
            await Settle(dialog);
            if (Visible(comparison) || string.IsNullOrWhiteSpace(P(Field(dialog, "Feedback"), "Text")?.ToString()))
                Issue("editing an example to an invalid response must remove the old comparison and explain the error");
        }
        finally
        {
            Call(dialog, "Hide");
            for (var i = 0; i < 50 && operation.Status == AsyncStatus.Started; i++) await Task.Delay(20);
        }
    }

    private static async Task CheckProductGroups(object library, string suffix)
    {
        var dialog = New("SerialMonitor.WinUI.Views.ModbusPollingEditorDialog", New("SerialMonitor.WinUI.Models.ModbusPollingSettings"));
        dialog.GetType().GetProperty("ProductLibrary", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, library);
        S(dialog, "XamlRoot", P(Root, "XamlRoot"));
        var operation = (IAsyncInfo)Call(dialog, "ShowAsync")!;
        try
        {
            await Settle(dialog);
            await Flyout(dialog, "ProductFlyout", "ProductGroupsButton", "definitions-groups" + suffix, async content =>
            {
                var add = Field(dialog, "AddProductGroupsButton");
                for (var i = 0; i < 100 && P(add, "IsEnabled") is not true; i++) await Task.Delay(20);
                S(Field(dialog, "ProductUnit"), "Text", "12");
                // TextChanged can still be queued after UpdateLayout under load.
                var preview = Field(dialog, "RangePreview");
                bool TargetVisible() => P(preview, "Text")?.ToString()?.StartsWith("ID 12 · FC") == true;
                for (var i = 0; i < 100 && !TargetVisible(); i++) await Task.Delay(20);
                await Settle(content);
                if (P(add, "IsEnabled") is not true || P(Field(dialog, "IncludeGroups"), "IsChecked") is not false ||
                    !TargetVisible())
                    Issue("read group preview must show the chosen target without enabling polling");
                await CaptureFlyoutSurface(content, "definitions-groups" + suffix);
                InvokeDefinitionButton(add);
                await Task.Delay(100);
            });
            await Probe(dialog, "definitions-groups-added" + suffix);
            if (N(P(Field(dialog, "GroupList"), "Items")!, "Count") == 0 || P(P(dialog, "Model")!, "Enabled") is not false)
                Issue("the generated groups were not added as excluded drafts");
        }
        finally
        {
            Call(dialog, "Hide");
            for (var i = 0; i < 50 && operation.Status == AsyncStatus.Started; i++) await Task.Delay(20);
        }
    }

    private static Task CheckDefinitionAuthoringGuide(object dialog, string suffix) =>
        Flyout(dialog, "GuideFlyout", "GuideButton", "definitions-guide" + suffix, async content =>
        {
            string? copied = null;
            Func<string, CancellationToken, Task> capture = (text, _) => { copied = text; return Task.CompletedTask; };
            dialog.GetType().GetProperty("CopyTextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, capture);
            InvokeDefinitionButton(Field(dialog, "CopyGuideButton"));
            for (var i = 0; i < 100 && copied is null; i++) await Task.Delay(20);
            var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_authoring.md"));
            if (copied != expected || !Visible(Field(dialog, "GuideFeedback")))
                Issue("the AI guide must copy the bundled instructions and show feedback");
            await CaptureFlyoutSurface(content, "definitions-guide" + suffix);
        });

    private static void CheckPreviewColumns(object header, object list, params string[] fields)
    {
        var headings = Tree(header).Where(e => e.GetType().Name == "TextBlock" && Visible(e)).ToArray();
        var first = ((IEnumerable)P(list, "Items")!).Cast<object>().FirstOrDefault();
        if (first is null || headings.Length != fields.Length)
        {
            Issue("missing preview headings or rows");
            return;
        }
        var cells = Tree(list).Where(e => e.GetType().Name == "TextBlock" && Visible(e)).ToArray();
        for (var i = 0; i < fields.Length; i++)
        {
            var text = P(first, fields[i])?.ToString();
            var cell = cells.FirstOrDefault(e => P(e, "Text")?.ToString() == text);
            if (cell is null) { Issue($"missing preview cell {fields[i]}"); continue; }
            var transform = Call(cell, "TransformToVisual", headings[i])!;
            var offset = ((Rect)Call(transform, "TransformBounds", new Rect(0, 0, 1, 1))!).Left;
            if (Math.Abs(offset) > 1) Issue($"preview column {fields[i]} is misaligned by {offset:F1} DIP");
        }
    }

    private static async Task CaptureFlyoutSurface(object content, string name)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") != "1") return;
        await Settle(content);
        var parent = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetParent")!;
        var surface = content;
        while (parent.Invoke(null, [surface]) is { } container && container.GetType().Name != "FlyoutPresenter")
        {
            if (N(container, "ActualWidth") <= 0 || N(container, "ActualHeight") <= 0) break;
            surface = container;
        }
        await CaptureElement(surface, name);
    }

    private static void InvokeDefinitionButton(object button)
    {
        var peer = New("Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer", button);
        var invoke = Call(peer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "Invoke"))!;
        FindType("Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider").GetMethod("Invoke")!.Invoke(invoke, null);
    }
}

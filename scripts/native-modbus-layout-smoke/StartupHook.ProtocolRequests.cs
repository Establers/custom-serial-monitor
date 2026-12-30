using System.Collections;

public static partial class StartupHook
{
    private static async Task CheckProtocolRequests(object startupModel, string suffix)
    {
        var analyzer = New("SerialMonitor.Core.Protocols.ModbusRtuAnalyzer", 10000, 16L * 1024 * 1024, 4L * 1024 * 1024);
        var children = P(Root, "Children")!;
        try
        {
            var folder = Path.GetDirectoryName(Output)!;
            var example = Path.Combine(folder, "sample.json");
            await File.WriteAllTextAsync(example, """
                {"schemaVersion":1,"unitId":1,"name":"메인 PCB","points":[
                  {"name":"운전 상태","area":3,"address":0,"valueType":"UInt32","initialValue":"0"},
                  {"name":"온도 정보","area":3,"address":20,"valueType":"UInt32","initialValue":"0"},
                  {"name":"센서 정보","area":4,"address":100,"valueType":"UInt32","initialValue":"0"},
                  {"name":"운전 설정","area":3,"address":200,"valueType":"UInt32","writable":true,"initialValue":"0"}
                ]}
                """);
            var library = New("SerialMonitor.WinUI.Services.ModbusDeviceLibrary", Path.Combine(folder, "products"), example);
            var model = New("SerialMonitor.WinUI.ViewModels.ProtocolViewModel", analyzer, library);
            S(model, "Modbus", P(startupModel, "Modbus"));
            var catalog = (Task)Call(model, "LoadMonitorCatalogAsync")!;
            await catalog;
            var product = ((IEnumerable)P(P(catalog, "Result")!, "Items")!).Cast<object>().Single();
            Call(model, "AssignMonitorProduct", 1, product);
            S(model, "SelectedViewIndex", 1);
            var view = New("SerialMonitor.WinUI.Views.ProtocolView");
            var border = New("Microsoft.UI.Xaml.Controls.Border");
            S(border, "Background", New("Microsoft.UI.Xaml.Media.SolidColorBrush", Windows.UI.Color.FromArgb(255, 32, 32, 32)));
            S(border, "HorizontalAlignment", "Center");
            S(border, "VerticalAlignment", "Center");
            S(border, "RequestedTheme", "Dark");
            S(view, "DataContext", model);
            S(view, "Width", suffix == "-1280x900" ? 1120d : 784d);
            S(view, "Height", 356d);
            S(border, "Child", view);
            Call(children, "Add", border);
            for (int i = 0; i < 50 && !Visible(view); i++) await Settle(view);
            if (!Visible(view)) throw new InvalidOperationException("The sample Protocol panel was not loaded.");
            var start = DateTimeOffset.Now.AddSeconds(-12);
            void Receive(int ms, params byte[] payload)
            {
                ushort crc = 65535;
                foreach (var b in payload)
                {
                    crc ^= b;
                    for (int i = 0; i < 8; i++) crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
                }
                byte[] frame = [.. payload, (byte)crc, (byte)(crc >> 8)];
                Call(analyzer, "TryEnqueue", new ReadOnlyMemory<byte>(frame),
                    Enum.Parse(FindType("SerialMonitor.Core.Protocols.ProtocolDirection"), "Rx"),
                    1L, start.AddMilliseconds(ms), New("SerialMonitor.Core.Protocols.ProtocolInputTiming"));
            }
            for (var i = 0; i < 12; i++)
            {
                var t = i * 1000;
                Receive(t, 1, 3, 0, 0, 0, 2);
                Receive(t + 12, 1, 3, 4, 0, 1, 0, 2);
                if (i % 5 == 0)
                {
                    Receive(t + 100, 1, 3, 0, 20, 0, 2);
                    Receive(t + 115, 1, 3, 4, 0, 230, 0, 41);
                }
                if (i % 2 == 1)
                {
                    Receive(t + 200, 1, 4, 0, 100, 0, 2);
                    if (i == 11) Receive(t + 206, 1, 0x84, 6);
                    else Receive(t + 211, 1, 4, 4, 0, 250, 0, 42);
                }
                if (i is 1 or 3 or 10)
                {
                    Receive(t + 300, 1, 16, 0, 200, 0, 2, 4, 0, 1, 0, 240);
                    Receive(t + 318, 1, 16, 0, 200, 0, 2);
                }
            }
            var frames = (IList)P(model, "Frames")!;
            for (int i = 0; i < 100 && frames.Count != 48; i++) { await Task.Delay(30); Call(model, "Refresh", true); }
            if (frames.Count != 48) throw new InvalidOperationException($"Expected 48 sample frames, got {frames.Count}.");
            S(model, "SelectedFrame", frames[^1]);
            await Probe(view, "request-packets" + suffix);
            Call(Field(view, "PacketList"), "ScrollIntoView", frames[^1]);
            await Settle(view);
            await CaptureElement(border, Case);
            void SelectRequests()
            {
                var peer = New("Microsoft.UI.Xaml.Automation.Peers.RadioButtonAutomationPeer", Field(view, "RequestsButton"));
                var select = Call(peer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "SelectionItem"))!;
                FindType("Microsoft.UI.Xaml.Automation.Provider.ISelectionItemProvider").GetMethod("Select")!.Invoke(select, null);
                GC.KeepAlive(peer);
            }
            SelectRequests();
            S(view, "Height", 224d);
            await Probe(view, "requests" + suffix);
            await CaptureElement(border, Case);
            var list = Field(view, "RequestList");
            var rows = (IList)P(model, "RequestRows")!;
            if (!Visible(list) || rows.Count != 4 || Visible(Field(view, "PacketWorkspace")))
                throw new InvalidOperationException("The request summary did not replace the packet list.");
            if (P(rows[2]!, "Description")?.ToString()?.Contains("센서 정보") != true) Issue("Linked product label is missing.");
            var listPeer = New("Microsoft.UI.Xaml.Automation.Peers.ListViewAutomationPeer", list);
            var itemPeer = ((IEnumerable)Call(listPeer, "GetChildren")!).Cast<object>().ElementAt(2);
            var invoke = Call(itemPeer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "Invoke"));
            FindType("Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider").GetMethod("Invoke")!.Invoke(invoke, null);
            S(view, "Height", 356d);
            await Probe(view, "request-filter" + suffix);
            if (frames.Count != 12 || !Visible(Field(view, "RequestFilterButton"))) Issue("Request filter did not show six exchanges.");
            if (P(Field(view, "PacketsButton"), "IsChecked") is not true || P(Field(view, "RequestsButton"), "IsChecked") is true)
                Issue("The packet switch is not selected after opening a request.");
            Call(Field(view, "PacketList"), "ScrollIntoView", frames[^1]);
            await Settle(view);
            await CaptureElement(border, Case);
            InvokeDefinitionButton(Field(view, "RequestFilterButton"));
            await Settle(view);
            if (frames.Count != 48) Issue("Removing the request filter did not restore all packets.");
            SelectRequests();
            S(view, "Width", 450d);
            S(view, "Height", 304d);
            S(border, "RequestedTheme", "Light");
            S(border, "Background", New("Microsoft.UI.Xaml.Media.SolidColorBrush", Windows.UI.Color.FromArgb(255, 250, 250, 250)));
            await Probe(view, "requests-docked" + suffix);
            if (!Visible(list) || !Visible(Field(view, "RequestCompactHeader")) || rows.Count != 4)
                Issue("The docked request list is not showing four compact rows.");
            await CaptureElement(border, Case);
        }
        finally
        {
            Call(children, "Clear");
            await Settle(Root);
            await ((IAsyncDisposable)analyzer).DisposeAsync();
        }
    }
}

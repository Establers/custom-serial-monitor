using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;

public static partial class StartupHook
{
    private static async Task CheckTabGroupsAsync(object host, object window, string path)
    {
        var pages = new List<object> { window };
        var names = new[] { "메인보드", "부트 로그", "통신 모듈", "전원부", "온도 센서" };
        var drafts = new[] { "status", "version", "AT+CSQ", "meas?", "read temp" };
        for (var i = 0; i < names.Length; i++)
        {
            if (i > 0) pages.Add(Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!);
            var vm = Field(pages[i], "_viewModel");
            Set(Get(vm, "SerialTab"), "Alias", names[i]);
            Set(Get(vm, "Commands"), "CurrentCommandText", drafts[i]);
            await ConnectMock(vm);
            await Until(() => (bool)Field(pages[i], "_isXtermReady"), "Ready " + names[i]);
        }
        Call(host, "Select", window);
        var workspace = Field(host, "_workspace");
        var items = (IDictionary)Field(host, "_items");
        var pointer = Environment.GetEnvironmentVariable("SERIAL_TABS_POINTER") == "1";
        var app = Process.GetCurrentProcess().MainWindowHandle;
        var web = pages.Select(p => Get(Field(p, "XtermLogWebView"), "CoreWebView2")).ToArray();
        object Model(int i) => Field(pages[i], "_viewModel");
        int Count() => ((IList)Field(host, "_bars")).Count;
        bool Shown(int i) => Get(pages[i], "Visibility").ToString() == "Visible";
        void Move(int i, int j, string side)
        {
            var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
            Call(host, "MoveTab", pages[i], pages[j], Enum.Parse(drop, side), -1);
        }
        await Task.Delay(600);
        Check(!(bool)Get(host, "Blocked"), "No modal window during split");
        Move(2, 0, "Right");
        Check(Count() == 2 && Shown(0) && Shown(2), "Independent visible terminals");
        Move(3, 2, "Center");
        Move(4, 2, "Bottom");
        Call(host, "Select", pages[2]);
        Call(host, "Select", window);
        await Task.Delay(800);
        Check(Count() == 3 && Shown(0) && Shown(2) && Shown(4) && !Shown(1) && !Shown(3), "Three local selections");
        if (pointer) await DragGroupAsync(app, items[pages[1]]!, pages[0], .5, .86);
        else Move(1, 0, "Bottom");
        await Until(() => Count() == 4 && Shown(1), "Fourth group");
        Move(3, 2, "Left");
        Check(Count() == 4 && !Shown(3), "No fifth group");
        Call(host, "Select", window);
        await Task.Delay(1600);
        Check(Field(host, "_active") == window, "Focused tab stays selected while split settles");
        for (var i = 0; i < pages.Count; i++)
        {
            Check((bool)Get(Model(i), "IsConnected") && ReferenceEquals(web[i], Get(Field(pages[i], "XtermLogWebView"), "CoreWebView2")),
                $"Retained MOCK and WebView {i}");
            Check((string)Get(Get(Model(i), "Commands"), "CurrentCommandText") == drafts[i], $"Retained TX draft {i}");
            if (!Shown(i)) continue;
            Check((double)Get(Field(pages[i], "XtermLogWebView"), "ActualHeight") > 60 &&
                (double)Get(Field(pages[i], "CommandTextBox"), "ActualWidth") >= 100, $"Usable log and TX {i}");
            var read = (Windows.Foundation.IAsyncOperation<string>)Call(web[i], "ExecuteScriptAsync",
                "Array.from({length:terminal.buffer.active.length},(_,i)=>terminal.buffer.active.getLine(i).translateToString(true)).join('')")!;
            Check((await read.AsTask()).Contains("MOCK"), $"Live terminal {i}");
        }
        await Capture("groups");
        if (pointer)
        {
            var grip = ((IList)Field(host, "_dividers"))[0]!;
            var width = (double)Get(window, "ActualWidth");
            await DragGroupAsync(app, grip, pages[2], .2, .5);
            Check((double)Get(window, "ActualWidth") > width + 20, "Drag a divider");
        }
        Call(host, "ToggleTools");
        Check(Get(Field(window, "InspectorPanel"), "Visibility").ToString() == "Visible", "Shared tools shown");
        Call(host, "Select", pages[2]);
        Check(Get(Field(window, "InspectorPanel"), "Visibility").ToString() == "Collapsed" &&
            Get(Field(pages[2], "InspectorPanel"), "Visibility").ToString() == "Visible", "Tools follow selected tab");
        Call(host, "Cycle", false);
        Check(Field(host, "_active") == pages[3] && Shown(0) && Shown(1) && Shown(4), "Cycle in focused group only");
        Call(host, "ToggleZoom", pages[3]);
        Check(Shown(3) && !Shown(0) && !Shown(1) && !Shown(4), "Zoom without closing");
        Call(host, "ToggleZoom", pages[3]);
        Check(Shown(3) && Shown(0) && Shown(1) && Shown(4), "Restore after zoom");
        await Task.Delay(300);
        if (pointer) await DragGroupAsync(app, items[pages[1]]!, pages[0], .5, .56);
        else Move(1, 0, "Center");
        Check(Count() == 3 && !Shown(0) && Shown(1), "Empty group removed");
        Call(workspace, "Merge");
        Call(host, "RefreshWorkspace");
        Check(Count() == 1 && Shown(1), "Join all groups");
        Call(workspace, "Undo");
        Call(host, "RefreshWorkspace");
        Check(Count() == 3, "Undo merge");
        foreach (var page in pages) await InvokeAsync(Field(page, "_viewModel"), "DisconnectAsync", CancellationToken.None);
        await InvokeAsync(host, "CloseTabAsync", pages[4]);
        Check(Count() == 2, "Close last tab of group");
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Grouped app shutdown");
        using var profile = JsonDocument.Parse(File.ReadAllBytes(path));
        Check(profile.RootElement.GetProperty("TabLayout").GetProperty("First").GetProperty("TabIds").GetArrayLength() == 2,
            "Group membership persisted");
    }

    private static async Task DragGroupAsync(nint app, object from, object to, double u, double v)
    {
        Point At(object control, double x, double y)
        {
            var point = (Windows.Foundation.Point)Call(Call(control, "TransformToVisual", (object?)null)!,
                "TransformPoint", new Windows.Foundation.Point((double)Get(control, "ActualWidth") * x,
                    (double)Get(control, "ActualHeight") * y))!;
            var scale = (double)Get(Get(control, "XamlRoot"), "RasterizationScale");
            var value = new Point((int)(point.X * scale), (int)(point.Y * scale));
            if (!ClientToScreen(app, ref value)) throw new InvalidOperationException("No app coordinates");
            return value;
        }
        var start = At(from, .5, .5);
        var end = At(to, u, v);
        Check(app != 0 && GetAncestor(WindowFromPoint(start), 2) == app && GetAncestor(WindowFromPoint(end), 2) == app,
            "Test app owns both ends of drag");
        if (!GetCursorPos(out var saved)) throw new InvalidOperationException("No cursor");
        MoveMouse(start.X, start.Y);
        await Task.Delay(100);
        Check(GetAncestor(WindowFromPoint(start), 2) == app, "Test app owns press");
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            for (var step = 1; step <= 12; step++)
            {
                await Task.Delay(35);
                MoveMouse(start.X + (end.X - start.X) * step / 12, start.Y + (end.Y - start.Y) * step / 12);
            }
            await Task.Delay(180);
        }
        finally
        {
            mouse_event(4, 0, 0, 0, 0);
            SetCursorPos(saved.X, saved.Y);
        }
        await Task.Delay(500);
    }
}

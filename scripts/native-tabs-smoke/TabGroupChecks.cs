using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;

public static partial class StartupHook
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    private static void CheckTabTitleBar(object host, nint app)
    {
        var title = Get(Get(host, "AppWindow"), "TitleBar");
        if (!(bool)title.GetType().GetMethod("IsCustomizationSupported")!.Invoke(null, null)!) return;
        var layout = Field(host, "_layout");
        var scale = (double)Get(Get(layout, "XamlRoot"), "RasterizationScale");
        Check((bool)Get(host, "ExtendsContentIntoTitleBar") && (int)Get(title, "RightInset") > 0,
            "System caption buttons share the tab row");
        var origin = new Point();
        Check(app != 0 && ClientToScreen(app, ref origin), "Tab window client coordinates");
        Windows.Foundation.Rect Box(object element) => (Windows.Foundation.Rect)Call(
            Call(element, "TransformToVisual", layout)!, "TransformBounds",
            new Windows.Foundation.Rect(0, 0, (double)Get(element, "ActualWidth"), (double)Get(element, "ActualHeight")))!;
        int Hit(double x, double y)
        {
            var screenX = origin.X + (int)Math.Round(x * scale);
            var screenY = origin.Y + (int)Math.Round(y * scale);
            return (int)SendMessage(app, 0x84, 0, (screenX & 0xffff) | (screenY << 16)); // WM_NCHITTEST
        }
        const int client = 1, caption = 2;
        foreach (var bar in (IList)Field(host, "_bars"))
        {
            if (Get(Get(bar, "Row"), "Visibility").ToString() != "Visible") continue;
            var row = Box(Get(bar, "Row"));
            var strip = Get(bar, "Strip");
            var add = Box(Named(strip, "AddButton"));
            var split = Box(Get(bar, "Layout"));
            var tools = Box(Get(bar, "Tools"));
            var settings = Box(Get(bar, "Settings"));
            var middle = row.Top + row.Height / 2;
            var corner = row.Top == 0 && Math.Abs(row.Right - Box(layout).Right) < 1;
            var inset = corner ? (int)Get(title, "RightInset") / scale : 0;
            Check(add.Right <= split.Left && split.Right <= tools.Left && tools.Width > 0 && tools.Right <= settings.Left &&
                Math.Abs(row.Right - settings.Right - 2 - inset) < 1.1,
                "Only the top-right group leaves room for window controls");
            Check(Hit(row.Left + 14, middle) == client, "Tab strip receives pointer input");
            foreach (var button in new[] { add, split, tools, settings })
                Check(Hit(button.Left + button.Width / 2, middle) == client, "Group button receives clicks");
            if (corner || split.Left - add.Right > 8)
                Check(Hit((add.Right + split.Left) / 2, middle) == (row.Top == 0 ? caption : client),
                    "Only empty space on the top row moves the window");
        }
    }

    private static void CheckTabBackgrounds(object host)
    {
        foreach (var bar in (IList)Field(host, "_bars"))
        {
            var row = Get(bar, "Row");
            if (Get(row, "Visibility").ToString() != "Visible") continue;
            var page = Get(Get(bar, "Pane"), "Selected");
            foreach (var item in (IEnumerable)Get(Get(bar, "Strip"), "TabItems"))
            {
                var selected = Get(item, "Tag") == page;
                var edge = Named(item, "BottomBorderLine");
                Check(Get(Named(item, "TabDragVisualContainer"), "Visibility").ToString() == "Collapsed" &&
                    (double)Get(edge, "Opacity") == 1 &&
                    (Get(edge, "Visibility").ToString() == "Collapsed") == selected,
                    "No drag backdrop or missing bottom border after a tab gesture");
                var header = Get(item, "Header");
                var labels = ((IEnumerable)Get(header, "Children")).Cast<object>()
                    .Where(child => child.GetType().Name == "TextBlock").ToArray();
                Check(labels.Length > 0 && labels.All(label =>
                    ((Windows.UI.Text.FontWeight)Get(label, "FontWeight")).Weight == 400),
                    "Selected and unselected tab labels keep normal weight");
                Check(labels.All(label => (double)Get(label, "FontSize") == 12),
                    "Tab captions and port names use the default tab size");
                Check(!Tree(header).Any(child => child.GetType().GetProperty("Name")?.GetValue(child) as string == "TabSelectionLine"),
                    "Tab labels have no selection underline");
            }
            var canvas = Field(page, "CuteBackgroundCanvas");
            Check(new[] { "ConnectionStateTextBlock", "VisibleLogFilterButton" }
                .All(name => (double)Get(Field(page, name), "FontSize") == 11),
                "Consistent connection and filter text");
            Check((double)Get(Field(page, "FileLoggingIcon"), "FontSize") == 12 &&
                (double)Get(Get(Field(page, "OpenSearchButton"), "Content"), "FontSize") == 12,
                "Compact logging and search icons");
            Check((double)Get(Get(Get(bar, "Settings"), "Content"), "FontSize") == 12 &&
                (double)Get(Field(page, "TerminalDirectInputMenuIcon"), "FontSize") == 12 &&
                (double)Get(Get(Field(page, "FollowLatestLogButton"), "Content"), "Width") == 12,
                "Consistent group and log action icons");
            Windows.Foundation.Point Origin(object element) => (Windows.Foundation.Point)Call(
                Call(element, "TransformToVisual", row)!, "TransformPoint", new Windows.Foundation.Point())!;
            var strip = Get(bar, "Strip");
            var actionsEdge = Named(row, "ConnectionTabActionsEdge");
            var right = Origin(actionsEdge);
            Check(Math.Abs(right.X - (double)Get(strip, "ActualWidth")) < 1 &&
                Math.Abs(right.X + (double)Get(actionsEdge, "ActualWidth") - (double)Get(row, "ActualWidth")) < 1 &&
                Math.Abs(right.Y + (double)Get(actionsEdge, "ActualHeight") - (double)Get(row, "ActualHeight")) < 1 &&
                Get(actionsEdge, "Background").Equals(Get(Named(strip, "RightBottomBorderLine"), "Background")),
                "Tab border continues under the action buttons to the right edge");
            var start = Origin(canvas);
            if ((bool)Field(page, "_splitMode"))
            {
                var commands = Field(page, "CommandsPanel");
                Check((string)Get(Field(page, "TxDestination"), "Text") == "MOCK >",
                    "Split prompt keeps the destination visible");
                Check(Math.Abs(Origin(commands).X) < 1 &&
                    Math.Abs((double)Get(commands, "ActualWidth") - (double)Get(row, "ActualWidth")) < 1 &&
                    Math.Abs(Origin(commands).Y + (double)Get(commands, "ActualHeight") - (double)Get(page, "ActualHeight")) < 1,
                    "Split TX reaches the pane edges");
            }
            Check(Math.Abs(start.X) < 1 && Math.Abs(start.Y) < 1 &&
                Math.Abs((double)Get(canvas, "ActualWidth") - (double)Get(row, "ActualWidth")) < 1 &&
                Origin(Field(page, "MainToolbar")).Y >= (double)Get(row, "ActualHeight"),
                "Background covers the tab strip while the toolbar stays below it");
        }
    }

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
        if (pointer)
        {
            // Keep only this disposable pointer-test window above parallel smoke
            // runs. Each drag still checks both endpoints before pressing.
            Check(app != 0 && SetWindowPos(app, -1, 0, 0, 0, 0, 3), "Pointer test window in front");
        }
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
        var preview = Field(host, "_preview");
        var left = Call(host, "HitTest", pages[1], new Windows.Foundation.Point(10, 150));
        Call(host, "SetDropPreview", left);
        await Task.Delay(250);
        var tint = Tree(preview).Single(c => c.GetType().Name == "Rectangle");
        Check(Get(preview, "Visibility").ToString() == "Visible" && !(bool)Get(preview, "IsHitTestVisible") &&
            Get(tint, "Stroke") is null && (double)Get(tint, "Opacity") is > 0 and < 1 &&
            !Tree(preview).Any(c => c.GetType().Name == "TextBlock"),
            "Split preview shows only a translucent fill");
        Call(host, "SetDropPreview", (object?)null);
        Check(Get(preview, "Visibility").ToString() == "Collapsed", "Split preview clears on exit");
        var toolTab = Get(Field(window, "InspectorTabView"), "SelectedItem");
        Check(((Windows.UI.Text.FontWeight)Get(Named(toolTab, "HeaderPresenter"), "FontWeight")).Weight == 400,
            "The selected tool tab keeps normal weight");
        if (pointer)
        {
            foreach (var page in new[] { pages[1], pages[2], window })
            {
                var item = items[page]!;
                await DragGroupAsync(app, item, item, .25, .5, clickThenHover: true);
                Check(Field(host, "_active") == page, "Click selects the tab before hovering over it");
                CheckTabBackgrounds(host);
            }
        }
        else CheckTabBackgrounds(host);
        CheckTabTitleBar(host, app);
        object Tools(object page) => Get(((IList)Field(host, "_bars")).Cast<object>()
            .Single(bar => Get(Get(bar, "Pane"), "Selected") == page), "Tools");
        bool Visible(object control) => Get(control, "Visibility").ToString() == "Visible";
        string ToolsLabel(object page) => (string)Xaml("Automation.AutomationProperties")
            .GetMethod("GetName")!.Invoke(null, [Tools(page)])!;
        async Task PressTools(object page, bool open)
        {
            var button = Tools(page);
            await Until(() => (bool)Get(button, "IsLoaded") && (double)Get(button, "ActualWidth") > 0 &&
                Visible(button) && (bool)Get(button, "IsEnabled"), "Serial tools button laid out and available");
            Press(button);
            await Until(() => Field(host, "_active") == page && Visible(Field(page, "InspectorPanel")) == open,
                $"Tools button sets the intended panel visibility to {open}");
            Check(Visible(Named(button, "PanelFill")) == open, "Panel icon follows the selected tab's tools");
        }
        var hide = ToolsLabel(window);
        await PressTools(window, false);
        var show = ToolsLabel(window);
        Check(hide.Length > 0 && show.Length > 0 && hide != show, "Tools button names the next action");
        await PressTools(window, true);
        Check(Get(Field(window, "InspectorTabView"), "SelectedItem") == toolTab, "Reopening preserves the tool tab");
        await CheckSplitDirectionsAsync(host, pages, pointer ? app : 0);
        if (!(bool)Field(window, "_isInspectorCollapsed")) Call(window, "ToggleInspectorCollapsed");
        Check(ToolsLabel(window) == show, "Collapsing at the divider also updates the tools button");
        Move(2, 0, "Right");
        Check(Count() == 2 && Shown(0) && Shown(2), "Independent visible terminals");
        await PressTools(window, true);
        await PressTools(pages[2], true);
        Check(!Visible(Field(window, "InspectorPanel")) && ToolsLabel(window) == show && ToolsLabel(pages[2]) == hide,
            "An inactive group's button transfers the open panel and updates both buttons");
        await PressTools(pages[2], false);
        Check(!(bool)Field(host, "_toolsOpen") && (bool)Field(window, "_isInspectorCollapsed"),
            "Shared tools leave single-tab collapse preferences intact");
        Move(3, 2, "Center");
        Move(4, 2, "Bottom");
        Call(host, "Select", pages[2]);
        Call(host, "Select", window);
        await Task.Delay(800);
        Check(Count() == 3 && Shown(0) && Shown(2) && Shown(4) && !Shown(1) && !Shown(3), "Three local selections");
        if (pointer)
        {
            FocusGroupControl(Field(window, "CommandTextBox"));
            await DragGroupAsync(app, items[pages[1]]!, window, .5, .86, cancel: true);
            Check(Count() == 3 && Field(host, "_gesture") is null, "Escape cancels tab drag");
            await DragGroupAsync(app, items[pages[1]]!, window, .5, .86);
        }
        else Move(1, 0, "Bottom");
        await Until(() => Count() == 4 && Shown(1), "Fourth group");
        Move(3, 2, "Left");
        Check(Count() == 4 && !Shown(3), "No fifth group");
        Call(host, "Select", window);
        await Task.Delay(1600);
        Check(Field(host, "_active") == window, "Focused tab stays selected while split settles");
        CheckTabBackgrounds(host);
        CheckTabTitleBar(host, app);
        if (!pointer)
        {
            var appWindow = Get(host, "AppWindow");
            var size = (Windows.Graphics.SizeInt32)Get(appWindow, "Size");
            var scale = (double)Get(Get(window, "XamlRoot"), "RasterizationScale");
            Call(appWindow, "Resize", new Windows.Graphics.SizeInt32((int)(680 * scale), size.Height));
            await Task.Delay(500);
            CheckTabTitleBar(host, app);
            foreach (var bar in (IList)Field(host, "_bars"))
                Check((double)Get(Get(bar, "Strip"), "ActualWidth") >= 140, "Narrow group retains usable tab space");
            Call(appWindow, "Resize", size);
            await Task.Delay(500);
        }
        void CheckGrip(object divider, bool stacked)
        {
            var thickness = stacked ? "ActualHeight" : "ActualWidth";
            var target = Get(divider, "Content");
            var line = Get(target, "Child");
            Check(Math.Abs((double)Get(target, thickness) - 6) < 1 &&
                Math.Abs((double)Get(line, thickness) - 1) < 1,
                "Thin workspace divider retains its drag target");
            Check(Get(line, "Background") is not null, "Both split directions have a visible boundary");
            Check(Xaml("Controls.ToolTipService").GetMethod("GetToolTip")!.Invoke(null, [divider]) is null &&
                Xaml("Automation.AutomationProperties").GetMethod("GetName")!.Invoke(null, [divider]) is string { Length: > 0 },
                "Workspace divider has an accessible name without a tooltip");
        }
        foreach (var divider in (IList)Field(host, "_dividers"))
            CheckGrip(divider, (bool)Get(Get(divider, "Tag"), "Stacked"));
        CheckGrip(Field(host, "_toolsHandle"), stacked: true);
        Check(Math.Abs((double)Get(Field(host, "_pages"), "ActualHeight") +
            (double)Get(Field(host, "_tools"), "ActualHeight") - (double)Get(Field(host, "_layout"), "ActualHeight")) < 1,
            "Shared tools sit flush against the groups");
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
            double Width() => (double)Get(window, "ActualWidth");
            var width = Width();
            FocusGroupControl(grip);
            await DragGroupAsync(app, grip, pages[2], .2, .5, cancel: true);
            Check(Math.Abs(Width() - width) < 1 && Field(host, "_gesture") is null, "Escape restores the divider");
            await DragGroupAsync(app, grip, window, .1, .5);
            var minimum = Width();
            Check(Math.Abs(minimum - 286) <= 1, "Drag to the left limit");
            await DragGroupAsync(app, grip, pages[2], .11, .5);
            Check(Width() > minimum + 40, "First inward drag moves the constrained divider");
            await DragGroupAsync(app, grip, window, .1, .5);
            FocusGroupControl(grip);
            PostSetupKey(0x27, 0x4d);
            await Until(() => Width() > minimum + 10, "First Right key moves the constrained divider");
        }
        var update = Field(window, "UpdateStatusButton");
        Call(host, "Select", window);
        Call(window, "UpdateStatusButton_Click", update, null);
        Check((bool)Field(host, "_toolsOpen") && (bool)Field(window, "_isInspectorCollapsed") &&
            Get(Field(window, "InspectorPanel"), "Visibility").ToString() == "Visible" &&
            Get(Field(window, "InspectorTabView"), "SelectedItem") == Field(window, "AboutTabViewItem"),
            "Update opens shared About without changing the single-pane preference");
        if (pointer)
        {
            Set(update, "Visibility", Enum.Parse(Xaml("Visibility"), "Visible"));
            await Task.Delay(350);
            foreach (var control in new[] { Field(window, "UpdateCheckButton"), update })
            {
                FocusGroupControl(control);
                await PressQuickFindAsync();
                await Until(() => Get(Field(window, "SearchBar"), "Visibility").ToString() == "Visible" &&
                    Get(Field(pages[2], "SearchBar"), "Visibility").ToString() == "Collapsed",
                    "Ctrl+F from shared control searches only the active serial tab");
                Press(Field(window, "CloseSearchButton"));
                await Task.Delay(200);
            }
            await CheckShortToolsDragAsync(host, app);
        }
        Call(host, "Select", pages[2]);
        Check(Get(Field(window, "InspectorPanel"), "Visibility").ToString() == "Collapsed" &&
            Get(Field(pages[2], "InspectorPanel"), "Visibility").ToString() == "Visible", "Tools follow selected tab");
        Call(host, "Cycle", false);
        Check(Field(host, "_active") == pages[3] && Shown(0) && Shown(1) && Shown(4), "Cycle in focused group only");
        var selectedTab = items[pages[3]]!;
        Check((bool)Get(selectedTab, "IsSelected") && !(bool)Get(selectedTab, "UseSystemFocusVisuals"),
            "Cycling keeps the selected tab without a second system focus outline");
        Call(host, "ToggleZoom", pages[3]);
        Check(Shown(3) && !Shown(0) && !Shown(1) && !Shown(4), "Zoom without closing");
        await Task.Delay(300);
        CheckTabTitleBar(host, app);
        var wasOpen = Visible(Field(pages[3], "InspectorPanel"));
        await PressTools(pages[3], !wasOpen);
        await PressTools(pages[3], wasOpen);
        Check((bool)Get(workspace, "Zoomed") && (bool)Field(host, "_toolsOpen"),
            "Toggling the zoomed tab's tools preserves the split layout and shared tools");
        if (pointer)
        {
            var page = pages[3];
            Call(page, "FocusSearchBox", "group check");
            await Until(() => Get(Field(page, "SearchTextBox"), "FocusState").ToString() != "Unfocused",
                "Search focused in zoomed group");
            PostSetupKey(0x1b, 1);
            await Until(() => Get(Field(page, "SearchBar"), "Visibility").ToString() == "Collapsed",
                "Escape dismisses search first");
            Check((bool)Get(workspace, "Zoomed"), "Search dismissal preserves zoom");
            FocusGroupControl(Field(page, "InspectorDockHandle"));
            PostSetupKey(0x1b, 1);
            await Task.Delay(200);
            Check((bool)Get(workspace, "Zoomed"), "Inspector consumes Escape before the workspace");
            FocusGroupControl(Field(page, "TabConnectionAction"));
            PostSetupKey(0x1b, 1);
            await Until(() => !(bool)Get(workspace, "Zoomed"), "Unhandled Escape restores the split");
        }
        else Call(host, "ToggleZoom", pages[3]);
        Check(Shown(3) && Shown(0) && Shown(1) && Shown(4), "Restore after zoom");
        await Task.Delay(300);
        CheckTabBackgrounds(host);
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
        Call(host, "Select", pages[1]);
        var selected = (Guid)Get(Get(Model(1), "SerialTab"), "Id");
        var profileType = Field(host, "_sshProfiles").GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var sshProfile = Activator.CreateInstance(profileType, "Lab", "board.invalid", 2222, "test", null)!;
        Call(host, "OpenSsh", sshProfile, null);
        var ssh = Field(host, "_active");
        var side = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        Call(host, "MoveTab", ssh, pages[2], Enum.Parse(side, "Right"), -1);
        Check(!Visible(Tools(ssh)), "SSH has no serial tools button");
        Check(Count() == 3 && Field(host, "_active") == ssh && Field(ssh, "_connection") is null,
            "Disconnected SSH group active on exit");
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Grouped app shutdown");
        using var profile = JsonDocument.Parse(File.ReadAllBytes(path));
        var first = profile.RootElement.GetProperty("TabLayout").GetProperty("First");
        Check(first.GetProperty("TabIds").GetArrayLength() == 2 &&
            first.GetProperty("SelectedId").GetGuid() == selected &&
            profile.RootElement.GetProperty("SelectedSerialTabId").GetGuid() == selected,
            "SSH exit preserves the selected tab of the first serial group");
    }

    private static async Task CheckShortToolsDragAsync(object host, nint app)
    {
        var tools = Field(host, "_tools");
        var grip = Field(host, "_toolsHandle");
        var appWindow = Get(host, "AppWindow");
        var size = (Windows.Graphics.SizeInt32)Get(appWindow, "Size");
        var scale = (double)Get(Get(tools, "XamlRoot"), "RasterizationScale");
        var preferred = (double)Field(host, "_toolsHeight");
        double Height() => (double)Get(tools, "ActualHeight");
        Call(appWindow, "Resize", new Windows.Graphics.SizeInt32(size.Width, (int)(360 * scale)));
        await Until(() => Height() < preferred - 30, "Short window constrains shared tools");
        var actual = Height();
        FocusGroupControl(grip);
        await DragGroupAsync(app, grip, tools, .5, .2, cancel: true);
        Check(Math.Abs(Height() - actual) < 1 && (double)Field(host, "_toolsHeight") == preferred,
            "Escape restores both visible and preferred tool heights");
        await DragGroupAsync(app, grip, tools, .35, .15);
        Check(Height() < actual - 10, "First downward drag starts at the visible tool height");
        Call(appWindow, "Resize", size);
        await Task.Delay(400);
    }

    private static void FocusGroupControl(object control) =>
        Check((bool)Call(control, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"))!,
            "Focus " + Get(control, "Name"));

    private static async Task DragGroupAsync(nint app, object from, object to, double u, double v,
        bool cancel = false, bool clickThenHover = false, Action? inspectDrop = null)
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
        // A transient tooltip can briefly cover the divider after a cancelled drag.
        await Until(() => app != 0 && GetAncestor(WindowFromPoint(start), 2) == app && GetAncestor(WindowFromPoint(end), 2) == app,
            "Test app owns both ends of drag");
        if (!GetCursorPos(out var saved)) throw new InvalidOperationException("No cursor");
        MoveMouse(start.X, start.Y);
        await Task.Delay(100);
        Check(GetCursorPos(out var cursor) && GetAncestor(WindowFromPoint(cursor), 2) == app &&
            Math.Abs(cursor.X - start.X) < 3 && Math.Abs(cursor.Y - start.Y) < 3,
            "Cursor is still over the test control");
        if (clickThenHover)
        {
            // Move across the same header after release, with no button down.
            try
            {
                mouse_event(2, 0, 0, 0, 0);
                mouse_event(4, 0, 0, 0, 0);
                await Until(() => (bool)Get(from, "IsSelected"), "Tab selected on release");
                MoveMouse(end.X, end.Y);
                await Task.Delay(150);
            }
            finally { SetCursorPos(saved.X, saved.Y); }
            await Task.Delay(250);
            return;
        }
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            for (var step = 1; step <= 12; step++)
            {
                await Task.Delay(35);
                MoveMouse(start.X + (end.X - start.X) * step / 12, start.Y + (end.Y - start.Y) * step / 12);
            }
            await Task.Delay(180);
            inspectDrop?.Invoke();
            if (cancel)
            {
                PostSetupKey(0x1b, 1);
                await Task.Delay(180);
            }
        }
        finally
        {
            mouse_event(4, 0, 0, 0, 0);
            SetCursorPos(saved.X, saved.Y);
        }
        await Task.Delay(500);
    }
}

using System.Collections;
using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Rect = Windows.Foundation.Rect;

public static partial class StartupHook
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    private static bool ShownInRow(object element) => Get(element, "Visibility").ToString() == "Visible";

    private static void CheckTabTitleBar(object host, nint app, bool allTabs = false)
    {
        var title = Get(Get(host, "AppWindow"), "TitleBar");
        var custom = (bool)title.GetType().GetMethod("IsCustomizationSupported")!.Invoke(null, null)!;
        var layout = Field(host, "_layout");
        var scale = (double)Get(Get(layout, "XamlRoot"), "RasterizationScale");
        var inset = (int)Get(title, "RightInset") / scale;
        if (custom) Check((bool)Get(host, "ExtendsContentIntoTitleBar") && inset > 0,
            "System caption buttons share the tab row");
        var origin = new Point();
        Check(app != 0 && ClientToScreen(app, ref origin), "Tab window client coordinates");
        Rect Box(object element) => (Rect)Call(Call(element, "TransformToVisual", layout)!, "TransformBounds",
            new Rect(0, 0, (double)Get(element, "ActualWidth"), (double)Get(element, "ActualHeight")))!;
        int Hit(double x, double y)
        {
            var screenX = origin.X + (int)Math.Round(x * scale);
            var screenY = origin.Y + (int)Math.Round(y * scale);
            return (int)SendMessage(app, 0x84, 0, (screenX & 0xffff) | (screenY << 16)); // WM_NCHITTEST
        }
        var finder = Xaml("Media.VisualTreeHelper").GetMethods().Single(m => m.Name == "FindElementsInHostCoordinates"
            && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(Windows.Foundation.Point));
        var width = Box(layout).Width;
        var moved = false;
        var previous = new List<Rect>();
        foreach (var bar in (IEnumerable)Get(host, "Headers"))
        {
            if (!ShownInRow(Get(bar, "Row"))) continue;
            var row = Box(Get(bar, "Row"));
            var middle = row.Top + row.Height / 2;
            var limit = Math.Min(row.Right, row.Top == 0 ? width - inset : width);
            var edge = row.Left;
            Check(row.Width > 0 && row.Right <= width + 1 && previous.All(p => p.Right <= row.Left + 1 ||
                p.Left >= row.Right - 1 || p.Bottom <= row.Top + 1 || p.Top >= row.Bottom - 1), "No overlapping tab rows");
            previous.Add(row);
            void Button(object target)
            {
                var box = Box(target);
                var name = Get(target, "Name");
                Check(ShownInRow(target) && box.Width > 0 && box.Left >= edge - 1 && box.Right <= limit + .5,
                    $"{name} fits between {edge} and {limit}: {box}");
                var x = box.Left + box.Width / 2;
                Check(Hit(x, middle) == 1, $"{name} is client input at {x}, {middle}");
                var hits = (IEnumerable)finder.Invoke(null, [new Windows.Foundation.Point(x, middle), layout])!;
                Check(hits.Cast<object>().Contains(target), $"{name} receives XAML input without clipping");
                edge = box.Right;
            }
            if (ShownInRow(Get(bar, "Compact")))
            {
                Check(!allTabs && ((string)Get(Get(bar, "Caption"), "Text")).Length > 0, "Compact tab shows a name");
                Button(Get(bar, "Picker"));
                if (ShownInRow(Get(bar, "Close"))) Button(Get(bar, "Close"));
                if (ShownInRow(Get(bar, "Add"))) Button(Get(bar, "Add"));
            }
            else
            {
                var strip = Get(bar, "Strip");
                // The default style also reports Hidden after loading, too late
                // to prevent registration of the strip-wide accelerator tooltip.
                var placement = Xaml("UIElement").GetProperty("KeyboardAcceleratorPlacementModeProperty")!.GetValue(null)!;
                Check(Call(strip, "ReadLocalValue", placement)?.ToString() == "Hidden",
                    "Tab strip suppresses its shortcut tooltip independently of the loaded style");
                Check(((IEnumerable)Get(strip, "KeyboardAccelerators")).Cast<object>().Any(key =>
                        Get(key, "Key").ToString() == "F4" && Get(key, "Modifiers").ToString() == "Control" &&
                        (bool)Get(key, "IsEnabled")), "Ctrl+F4 remains enabled");
                var items = ((IEnumerable)Get(strip, "TabItems")).Cast<object>().ToArray();
                if (allTabs) Check(items.Length == 5, "Five tabs remain after merging");
                foreach (var item in items)
                {
                    if (!allTabs && !(bool)Get(item, "IsSelected")) continue;
                    var box = Box(item);
                    Check(box.Width > 0 && box.Left >= row.Left - 1 && Hit(box.Left + 15, middle) == 1,
                        "Visible native tab receives pointer input");
                    Button(Named(item, "CloseButton"));
                }
                Button(Named(strip, "AddButton"));
            }
            var actions = ShownInRow(Get(bar, "Actions"));
            var gapEnd = actions ? Box(Get(bar, "Layout")).Left : limit;
            if (gapEnd - edge > 8)
            {
                var drag = custom && row.Top == 0;
                Check(Hit((edge + gapEnd) / 2, middle) == (drag ? 2 : 1), "Only the top row moves the window");
                moved |= drag;
            }
            if (!actions) continue;
            Button(Get(bar, "Layout"));
            Button(Get(bar, "Tools"));
            Button(Get(bar, "Settings"));
        }
        Check(!custom || moved, "The window still has a drag target");
    }

    private static async Task CheckNarrowHeadersAsync(object host, nint hwnd, List<object> pages)
    {
        var app = Get(host, "AppWindow");
        var workspace = Field(host, "_workspace");
        var initial = (SizeInt32)Get(app, "Size");
        var scale = (double)Get(Get(Field(host, "_layout"), "XamlRoot"), "RasterizationScale");
        var right = Enum.Parse(workspace.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!, "Right");
        void Split(int i) => Call(host, "MoveTab", pages[i], pages[i - 1], right, -1);
        async Task Size(int width, bool merged = false)
        {
            Call(app, "Resize", new SizeInt32((int)Math.Round(width * scale), initial.Height));
            await Task.Delay(450);
            CheckTabTitleBar(host, hwnd, merged);
        }
        object ActiveBar() => Field(host, "_sharedHeader");
        async Task<object[]> OpenList()
        {
            var picker = Get(ActiveBar(), "Picker");
            var menu = Get(picker, "Flyout");
            Press(picker);
            await Until(() => (bool)Get(menu, "IsOpen"), "Open compact tab list");
            return ((IEnumerable)Get(menu, "Items")).Cast<object>().ToArray();
        }
        void Invoke(object item) => Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), item)!, "Invoke");

        // Keep the window width fixed and let each intermediate TabView finish
        // scrolling before invoking the real layout menu. A resize can mask stale bounds.
        var bars = (IList)Field(host, "_bars");
        await Size(1200);
        foreach (var count in new[] { 4, 2, 4 })
        {
            for (var i = 1; i < count; i++)
            {
                Split(i);
                await Task.Delay(780);
            }
            var target = pages[count - 1];
            var owner = bars.Cast<object>().Single(b => Get(Get(b, "Pane"), "Selected") == target);
            Press(Get(owner, "Layout"));
            await Task.Delay(500);
            var root = Get(Field(host, "_layout"), "XamlRoot");
            var popups = (IEnumerable)Xaml("Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!.Invoke(null, [root])!;
            Invoke(popups.Cast<object>().SelectMany(p => Tree(Get(p, "Child"))).First(n =>
                n.GetType().Name == "MenuFlyoutItem" && Get(n, "Text").ToString() is "모두 합치기" or "Join all groups"));
            await Until(() => bars.Count == 1, "Join all groups from the menu");
            await Task.Delay(700);
            CheckTabTitleBar(host, hwnd, allTabs: true);
            var strip = Get(bars[0]!, "Strip");
            Check(Field(host, "_active") == target && Get(Get(strip, "SelectedItem"), "Tag") == target,
                "Menu merge preserves the selected tab and active terminal");
            await Size(1350, merged: true);
            await Size(1200, merged: true);
        }

        for (var cycle = 0; cycle < 3; cycle++)
        {
            Split(1);
            await Size(680);
            Split(2);
            Split(3);
            foreach (var width in new[] { 1200, 920, 800, 420, 320 }) await Size(width);
            if (cycle == 0)
            {
                var list = await OpenList();
                if (!ShownInRow(Get(ActiveBar(), "Actions")))
                    Check(new[] { "TabLayout", "TabTools", "TabSettings" }.All(name => list.Any(i => (string)Get(i, "Name") == name)),
                        "All overflow actions are available");
                Check(pages.All(page => list.Any(i => Get(i, "Tag") == page)), "All tabs listed across four columns");
                Invoke(list.Single(i => Get(i, "Tag") == pages[0]));
                await Until(() => Field(host, "_active") == pages[0], "Select a different group from the header");
                await Size(420);
                foreach (var action in new[] { "Add", "Settings", "Close" })
                {
                    Press(Get(ActiveBar(), action));
                    await Until(() => (bool)Get(host, "Blocked"), action + " opens a dialog");
                    await Task.Delay(350);
                    var dialog = Dialog(pages[0]);
                    var title = Get(dialog, "Title").ToString()!;
                    Check(!(bool)Field(host, "_allowClose") && action switch
                    {
                        "Settings" => title.Contains("메인보드"),
                        "Add" => title.Contains("새 탭"),
                        _ => title.Contains("닫을") && !Tree(dialog).Any(node =>
                            node.GetType().GetProperty("Text")?.GetValue(node) is string text && text.Contains("온도 센서"))
                    }, $"{action} reached the intended dialog for one tab: {title}");
                    Call(dialog, "Hide");
                    await Until(() => !(bool)Get(host, "Blocked"), "Cancel " + action);
                }
                await Size(260);
                var smallest = await OpenList();
                foreach (var (button, item) in new[] { ("Close", "CloseTab"), ("Add", "NewTab") })
                    Check(ShownInRow(Get(ActiveBar(), button)) || smallest.Any(i => (string)Get(i, "Name") == item),
                        $"{button} remains available at minimum width");
                Call(Get(Get(ActiveBar(), "Picker"), "Flyout"), "Hide");
            }
            await Size(800);
            Call(workspace, "Merge");
            Call(host, "RefreshWorkspace");
            await Size(1200, merged: true);
            for (var undo = 0; undo < 4; undo++) Call(workspace, "Undo");
            Call(host, "RefreshWorkspace");
            await Task.Delay(300);
        }
        Call(host, "Select", pages[0]);
        Split(1);
        await Size(558);
        Check(bars.Cast<object>().All(b => ShownInRow(Get(b, "Row"))), "Two independent group labels at 558 DIP");
        var bottom = Enum.Parse(right.GetType(), "Bottom");
        Call(host, "MoveTab", pages[2], pages[0], bottom, -1);
        Call(host, "MoveTab", pages[3], pages[1], bottom, -1);
        Call(host, "Select", pages[1]);
        await Size(420);
        if (Field(host, "_sharedHeader") is not null)
        {
            var target = pages[3];
            Invoke((await OpenList()).Single(i => Get(i, "Tag") == target));
            await Until(() => Field(host, "_active") == target, "Pick bottom right from the shared row");
            await Task.Delay(400);
            CheckTabTitleBar(host, hwnd);
            var pane = Call(workspace, "Find", target)!;
            Check(Get(ActiveBar(), "Pane") == pane && ((string)Get(Get(ActiveBar(), "Caption"), "Text")).Contains("전원부"),
                "Shared caption and buttons belong to the bottom-right group");
            foreach (var command in new[] { "Settings", "Close" })
            {
                Press(Get(ActiveBar(), command));
                await Until(() => (bool)Get(host, "Blocked"), "Shared " + command);
                await Task.Delay(350);
                var dialog = Dialog(target);
                var text = Get(dialog, "Title") + " " + Get(dialog, "Content");
                Check(text.Contains("전원부") && !text.Contains("메인보드"), "Dialog targets only the selected lower group");
                Call(dialog, "Hide");
                await Until(() => !(bool)Get(host, "Blocked"), "Dismiss shared dialog");
            }
            // Neither idle tab asks for confirmation. A wrong click would silently
            // discard the top-left tab, even though the lower one was selected.
            Call(host, "Select", pages[0]);
            var upper = Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!;
            await Until(() => (bool)Field(upper, "_isXtermReady"), "Idle upper tab ready");
            Invoke((await OpenList()).Single(i => Get(i, "Tag") == target));
            await Until(() => Field(host, "_active") == target, "Return to lower group");
            await Task.Delay(350);
            Press(Get(ActiveBar(), "Add"));
            await Until(() => (bool)Get(host, "Blocked"), "Add from shared row");
            await Task.Delay(350);
            Press(Named(Dialog(target), "SecondaryButton"));
            var items = (IDictionary)Field(host, "_items");
            await Until(() => items.Count == 7 && !(bool)Get(host, "Blocked"), "Create idle tab without connecting");
            var lower = Field(host, "_active");
            Check(Call(workspace, "Find", lower) == pane, "New tab opens in the bottom-right group");
            await Until(() => (bool)Field(lower, "_isXtermReady"), "Idle lower tab ready");
            Press(Get(ActiveBar(), "Close"));
            await Until(() => items.Count == 6 && !(bool)Get(host, "Blocked"), "Close idle tab from shared row");
            Check(items.Contains(upper) && !items.Contains(lower), "Only the idle lower tab closed");
            await InvokeAsync(host, "CloseTabAsync", upper);
        }
        Call(host, "Select", pages[0]);
        Call(workspace, "Merge");
        Call(host, "RefreshWorkspace");
        Call(app, "Resize", initial);
        await Task.Delay(400);
        Check(pages.All(page => (bool)Get(Field(page, "_viewModel"), "IsConnected")), "Every MOCK tab remains connected");
    }
}

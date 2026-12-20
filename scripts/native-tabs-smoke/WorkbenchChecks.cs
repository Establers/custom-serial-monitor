using System.Collections;
using Windows.Foundation;
using Windows.Graphics;

public static partial class StartupHook
{
    // Rehost the actual workbench in an island belonging to this disposable
    // window. The bridge changes XAML rasterization, not the desktop DPI.
    private static async Task CheckWorkbenchAsync(object host, object window, object vm)
    {
        var layout = Field(host, "_layout");
        var app = Get(host, "AppWindow");
        var source = Activator.CreateInstance(Xaml("Hosting.DesktopWindowXamlSource"))!;
        Call(source, "Initialize", Get(app, "Id"));
        var bridge = Get(source, "SiteBridge");
        Set(host, "Content", Activator.CreateInstance(Xaml("Controls.Grid"))!);
        var custom = (bool)Get(host, "ExtendsContentIntoTitleBar");
        if (custom) await Until(() => Field(host, "_captionRoot") is null, "Original title root detached");
        Set(source, "Content", layout);
        Call(bridge, "Show");
        Call(bridge, "MoveInZOrderAtTop");
        async Task Size(int width, int height)
        {
            Call(app, "Resize", new SizeInt32(width, height));
            await Task.Delay(150);
            var client = (SizeInt32)Get(app, "ClientSize");
            Call(bridge, "MoveAndResize", new RectInt32(0, 0, client.Width, client.Height));
            await Task.Delay(350);
        }
        await Size(1200, 800);
        if (custom) await Until(() => ReferenceEquals(Field(host, "_captionRoot"), Get(layout, "XamlRoot")),
            "The title bar tracks the rehosted XAML root");
        var pages = new List<object> { window };
        for (var i = 0; i < 4; i++)
        {
            if (i > 0) pages.Add(Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!);
            var model = Field(pages[i], "_viewModel");
            Set(Get(model, "Commands"), "CurrentCommandText", $"draft {i}");
            await ConnectMock(model);
            await Until(() => (bool)Field(pages[i], "_isXtermReady"), "Ready for scale change");
        }
        Call(host, "Select", window);
        if ((bool)Field(window, "_isInspectorCollapsed")) Call(window, "ToggleInspectorCollapsed");
        var workspace = Field(host, "_workspace");
        void Move(int i, int j, string side)
        {
            var drop = workspace.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
            Call(host, "MoveTab", pages[i], pages[j], Enum.Parse(drop, side), -1);
        }
        // A nested horizontal split at its exact minimum used to throw in
        // Math.Clamp for a fractional caption inset, in both preview and commit.
        foreach (var scale in new[] { 1.9f, 2.1f })
        {
            Set(bridge, "OverrideScale", scale);
            Call(bridge, "MoveAndResize", new RectInt32(0, 0, (int)Math.Round(1152 * scale), (int)Math.Round(565 * scale)));
            await Until(() => Math.Abs((double)Get(Get(layout, "XamlRoot"), "RasterizationScale") - scale) < .001 &&
                Math.Abs((double)Get(layout, "ActualWidth") - 1152) < 1, $"Fractional XAML scale {scale:P0}");
            Move(1, 0, "Right");
            await Task.Delay(300);
            if (custom)
            {
                var inset = (int)Get(Get(app, "TitleBar"), "RightInset");
                Check(inset > 0 && Math.Abs((double)Get(workspace, "TopRightInset") - (32 + inset / (double)scale)) < .001,
                    $"Caption inset uses the actual {scale:P0} layout scale");
            }
            var hit = Call(host, "HitTest", pages[2], new Point(1142, 240))!;
            Check(Get(hit, "Side").ToString() == "Right", "Preview third column at fractional scale");
            Move(2, 1, "Right");
            await Task.Delay(300);
            Check(((IList)Field(host, "_bars")).Count == 3 && (double)Get(pages[2], "ActualWidth") > 280,
                "Three usable columns at fractional scale");
            Call(workspace, "Undo");
            Call(workspace, "Undo");
            Call(host, "RefreshWorkspace");
        }
        foreach (var scale in new[] { 1f, 1.25f, 1.5f, 1f })
        {
            Set(bridge, "OverrideScale", scale);
            await Until(() => Math.Abs((double)Get(Get(layout, "XamlRoot"), "RasterizationScale") - scale) < .01,
                $"XAML at {scale:P0}");
            foreach (var (theme, image, w, h) in new[] { ("Dark", false, 1200, 800), ("Light", true, 1200, 800),
                         ("Light", false, 920, 640), ("Dark", true, 920, 640) })
            {
                Set(vm, "SelectedAppTheme", Enum.Parse(Get(vm, "SelectedAppTheme").GetType(), theme));
                Set(vm, "CuteBackgroundMode", image);
                await Size(w, h);
                Check(Get(layout, "ActualTheme").ToString() == theme &&
                      (double)Get(Field(window, "CuteBackgroundCanvas"), "Opacity") == (image ? 1 : 0),
                    $"{theme} background={image} {w}x{h}");
                CheckPaneEdges(host, scale, split: false);
            }
            await Size(1440, 920);
            Move(1, 0, "Right");
            Move(2, 1, "Bottom");
            Move(3, 0, "Top");
            Call(host, "Select", window);
            await Task.Delay(500);
            foreach (var page in new[] { pages[1], pages[2], pages[3], window })
            {
                Call(host, "Select", page);
                Call(layout, "UpdateLayout");
                CheckPaneEdges(host, scale, split: true);
            }
            var item = ((IDictionary)Field(host, "_items"))[window]!;
            var edge = (Point)Call(Call(item, "TransformToVisual", Field(host, "_pages"))!,
                "TransformPoint", new Point((double)Get(item, "ActualWidth"), 0))!;
            var target = Call(host, "HitTest", pages[3], new Point(edge.X - 5, edge.Y + 10))!;
            Call(host, "SetDropPreview", target);
            Call(layout, "UpdateLayout");
            var marker = Field(host, "_preview");
            var origin = (Point)Call(Call(marker, "TransformToVisual", item)!, "TransformPoint", new Point())!;
            var width = (double)Get(marker, "ActualWidth");
            Check((int)Get(target, "Index") == 1 && Math.Round(width * scale) == Math.Round(2 * scale) &&
                Math.Abs(origin.X + width / 2 - (double)Get(item, "ActualWidth")) * scale < 1 &&
                Math.Abs(origin.Y) * scale < 1 &&
                Math.Round(((double)Get(item, "ActualHeight") - (double)Get(marker, "ActualHeight")) * scale) == Math.Round(scale),
                $"Insertion marker fits the last tab at {scale:P0}");
            Call(host, "SetDropPreview", (object?)null);
            await Size(977, 703);
            CheckPaneEdges(host, scale, split: true);
            for (var i = 0; i < pages.Count; i++)
                Check((bool)Get(Field(pages[i], "_viewModel"), "IsConnected") &&
                    (string)Get(Field(pages[i], "CommandTextBox"), "Text") == $"draft {i}",
                    "Scale and layout preserve the MOCK connection and TX draft");
            Call(workspace, "Merge");
            Call(host, "RefreshWorkspace");
            await Task.Delay(350);
        }
        foreach (var page in pages) await InvokeAsync(Field(page, "_viewModel"), "DisconnectAsync", CancellationToken.None);
        await InvokeAsync(host, "ShutdownWindowAsync");
        GC.KeepAlive(source);
    }

    private static void CheckPaneEdges(object host, double scale, bool split)
    {
        var layout = Field(host, "_layout");
        var bars = (IList)Field(host, "_bars");
        Rect Box(object element) => (Rect)Call(Call(element, "TransformToVisual", layout)!, "TransformBounds",
            new Rect(0, 0, (double)Get(element, "ActualWidth"), (double)Get(element, "ActualHeight")))!;
        bool Near(double a, double b) => Math.Abs(a - b) * scale < 1.01;
        var area = Box(layout);
        var status = Box(Field(Field(host, "_active"), "StatusFooter"));
        Check(Near(area.Left, status.Left) && Near(area.Right, status.Right) && Near(area.Bottom, status.Bottom),
            "Full-width status bar at window bottom");
        Check(bars.Count == (split ? 4 : 1), "Expected group count");
        var stripe = Field(host, "_activeGroupStripe");
        Check((Get(stripe, "Visibility").ToString() == "Visible") == split &&
            !(bool)Get(stripe, "IsHitTestVisible"), "Active stripe only in split view and ignores pointer input");
        var panes = new List<Rect>();
        foreach (var bar in bars)
        {
            var page = Get(Get(bar, "Pane"), "Selected");
            Rect Control(string name) => Box(Field(page, name));
            var row = Box(Get(bar, "Row"));
            if (split && page == Field(host, "_active"))
            {
                var mark = Box(stripe);
                Check((double)Get(stripe, "Width") == 2 && Near(mark.Width, 2) &&
                    Near(mark.Left, row.Left) && Near(mark.Top, row.Top) && Near(mark.Bottom, row.Bottom),
                    "Active stripe follows the group and spans the entire tab row");
            }
            var toolbar = Control("ConnectionToolbar");
            var web = Control("XtermLogWebView");
            var tx = Control("CommandsPanel");
            var input = Control("CommandTextBox");
            var pane = new Rect(row.Left, row.Top, row.Width, tx.Bottom - row.Top);
            Check(new[] { toolbar, web, tx }.All(r => Near(r.Left, row.Left) && Near(r.Right, row.Right)),
                "Tab strip, toolbar, terminal and TX share both edges");
            Check(Near(row.Bottom, toolbar.Top) && Near(toolbar.Bottom, web.Top) &&
                Near(web.Bottom + 1, tx.Top) && web.Height > 45, "Only the resize line separates log and TX");
            Check(input.Width >= 60 && input.Top >= tx.Top && input.Bottom <= tx.Bottom,
                "Visible TX field stays in its row");
            if (!split)
            {
                var tools = Control("InspectorPanel");
                var eventsTab = Control("EventsTabViewItem");
                var settingsTab = Control("SettingsTabViewItem");
                Check(Near(eventsTab.Height, 24) && Near(eventsTab.Top, settingsTab.Top) &&
                    Near(eventsTab.Bottom, settingsTab.Bottom) && Near(eventsTab.Height, Control("InspectorDockHandle").Height),
                    "Tool tabs and move handle share a compact row");
                Check(Near(tx.Bottom, tools.Top) && Near(tools.Bottom, status.Top) &&
                    Near(tools.Left, tx.Left) && Near(tools.Right, tx.Right), "Tools flush with TX and footer");
                var events = Control("EventTableRows");
                Check(events.Height >= 24 && events.Bottom <= tools.Bottom + 1,
                    "Room for event data below the summary and column headers");
            }
            panes.Add(pane);
        }
        if (!split) return;
        var rows = panes.OrderBy(p => p.Y).ThenBy(p => p.X).ToArray();
        for (var i = 0; i < 4; i += 2)
            Check(Near(rows[i].Left, area.Left) && Near(rows[i].Right, rows[i + 1].Left) &&
                Near(rows[i + 1].Right, area.Right), "Two panes share one vertical boundary");
        for (var i = 0; i < 2; i++)
            Check(Near(rows[i].Top, area.Top) && Near(rows[i].Bottom, rows[i + 2].Top) &&
                Near(rows[i + 2].Bottom, status.Top), "Two panes share one horizontal boundary");
    }
}

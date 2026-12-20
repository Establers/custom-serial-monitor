using System.Reflection;
using Windows.Graphics;

public static partial class StartupHook
{
    private static async Task RunInspectorStability(object window)
    {
        var type = window.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Invoke(string method, params object?[] args) => type.GetMethod(method, flags)!.Invoke(window, args);
        void SetField(string name, object? value) => type.GetField(name, flags)!.SetValue(window, value);
        var dockType = type.GetMethod("DockInspector", flags)!.GetParameters()[0].ParameterType;
        var panel = Field(window, "InspectorPanel");
        var tabs = Field(window, "InspectorTabView");
        var terminal = Field(window, "XtermLogWebView");
        var selected = P(tabs, "SelectedItem");
        var surface = Field(window, "XtermLogSurface");
        var siblings = ((System.Collections.IEnumerable)P(P(surface, "Parent")!, "Children")!).Cast<object>();
        var getRow = FindType("Microsoft.UI.Xaml.Controls.Grid").GetMethod("GetRow")!;
        var logRow = getRow.Invoke(null, [surface]);
        void CheckTerminalVisible()
        {
            // Check immediately. A short-lived opaque overlay is gone by the time layout settles.
            if (!Visible(terminal) || siblings.Any(child => child != surface &&
                P(child, "Visibility")?.ToString() == "Visible" && P(child, "Background") is not null &&
                Equals(getRow.Invoke(null, [child]), logRow)))
                Issue("A panel transition hid the terminal or covered its log row.");
        }
        void BeginResize(double extent)
        {
            SetField("_isInspectorResizeDragging", true);
            SetField("_activeInspectorResizePointerId", (uint?)123);
            SetField("_inspectorResizeStartX", 100d);
            SetField("_inspectorResizeStartY", 100d);
            SetField("_inspectorResizeStartHeight", extent);
            SetField("_pendingInspectorResizeHeight", extent);
        }
        Case = "inspector-rapid-docking";
        for (var i = 0; i < 90; i++)
        {
            Invoke("DockInspector", Enum.Parse(dockType, new[] { "Left", "Right", "Bottom" }[i % 3]));
            CheckTerminalVisible();
            if (i % 5 == 0)
            {
                Invoke("ToggleInspectorCollapsed");
                CheckTerminalVisible();
                Invoke("ToggleInspectorCollapsed");
                CheckTerminalVisible();
            }
            await Task.Delay(10);
        }
        await Settle(panel);
        if (!ReferenceEquals(terminal, Field(window, "XtermLogWebView")) || !ReferenceEquals(selected, P(tabs, "SelectedItem")))
            Issue("Rapid docking replaced the terminal or selected tab.");
        CheckTerminalVisible();
        Results.Add(new { name = Case, transitions = 90 });

        Case = "inspector-bottom-drag-outside";
        Invoke("CommitInspectorResize", 200d);
        await Settle(panel);
        var initialHeight = N(terminal, "ActualHeight");
        var revision = (long)Field(window, "_inspectorLayoutRevision");
        BeginResize(N(panel, "ActualHeight"));
        Invoke("UpdateInspectorResize", 100d, 180d);
        await Settle(panel);
        CheckTerminalVisible();
        if (N(terminal, "ActualHeight") <= initialHeight)
            Issue("A held bottom drag did not expose more terminal rows.");
        for (var i = 0; i < 200; i++) Invoke("UpdateInspectorResize", -5000d, 5000d + i);
        await Settle(panel);
        if (Visible(panel) || !(bool)Field(window, "_isInspectorResizeDragging") ||
            (long)Field(window, "_inspectorLayoutRevision") != revision)
            Issue("Moving past the bottom edge should clamp the panel without committing the gesture.");
        Invoke("UpdateInspectorResize", 5000d, -5000d);
        Invoke("UpdateInspectorResize", 100d, double.NaN);
        await Settle(panel);
        if (!Visible(panel) || N(terminal, "ActualHeight") < 179)
            Issue("Moving past the top edge did not leave space for the log.");
        // Capture loss and deactivation may both arrive for the same gesture.
        Invoke("FinishInspectorResize", Field(window, "InspectorResizeHandle"), false);
        Invoke("InterruptInspectorInteraction");
        if ((bool)Field(window, "_isInspectorResizeDragging") || Field(window, "_activeInspectorResizePointerId") is not null ||
            (long)Field(window, "_inspectorLayoutRevision") != revision + 1)
            Issue("Capture loss followed by deactivation must finish the drag exactly once.");
        Results.Add(new { name = Case, initialHeight, height = N(terminal, "ActualHeight") });

        Case = "inspector-slow-terminal-fit-coalescing";
        var originalOperation = Field(window, "_xtermFitOperation");
        var releaseFit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var concurrent = 0;
        var maximumConcurrent = 0;
        Func<bool, CancellationToken, Task> slowFit = async (_, token) =>
        {
            maximumConcurrent = Math.Max(maximumConcurrent, ++concurrent);
            try { if (++calls == 1) await releaseFit.Task.WaitAsync(token); }
            finally { concurrent--; }
        };
        var operationType = FindType("SerialMonitor.WinUI.Infrastructure.LatestRequestAsyncOperation`1").MakeGenericType(typeof(bool));
        var operation = Activator.CreateInstance(operationType, slowFit, CancellationToken.None, null)!;
        SetField("_xtermFitOperation", operation);
        try
        {
            for (var i = 0; i < 100; i++) Invoke("QueueXtermFit");
            await Task.Delay(80);
            for (var i = 0; i < 100; i++) Invoke("QueueXtermFit");
            await Task.Delay(80);
            var completion = (Task)Call(operation, "RunAsync", true)!;
            if (calls != 1) Issue("Resize bursts entered the terminal while a previous fit was still running.");
            releaseFit.SetResult();
            await completion.WaitAsync(TimeSpan.FromSeconds(2));
            if (calls != 2 || maximumConcurrent != 1) Issue("Fit requests were not limited to one active and one latest request.");
        }
        finally { releaseFit.TrySetResult(); SetField("_xtermFitOperation", originalOperation); }
        Results.Add(new { name = Case, requests = 200, calls, maximumConcurrent });

        foreach (var position in new[] { "Left", "Right", "Bottom" })
        {
            Case = $"inspector-interrupted-resize-{position}";
            Invoke("DockInspector", Enum.Parse(dockType, position));
            Call(P(window, "AppWindow")!, "Resize", new SizeInt32(1200, 800));
            await Settle(panel);
            // A second input device/window resize can change the workspace while
            // the splitter still owns capture. No synthetic desktop input is used.
            var dimension = position == "Bottom" ? "ActualHeight" : "ActualWidth";
            var start = N(panel, dimension);
            var target = position == "Bottom" ? 180d : 360d;
            if (Math.Abs(target - start) < 10) target += 20;
            BeginResize(start);
            Invoke("UpdateInspectorResize", 100d + (position == "Left" ? target - start : start - target),
                100d + start - target);
            await Settle(panel);
            if (Math.Abs(N(panel, dimension) - target) > 1)
                Issue("The panel did not track the pointer before release.");
            Call(P(window, "AppWindow")!, "Resize", new SizeInt32(800, 600));
            await Settle(panel);
            if ((bool)Field(window, "_isInspectorResizeDragging") || Field(window, "_activeInspectorResizePointerId") is not null)
                Issue("Workspace resize left a stale gesture that blocks docking and terminal fitting.");
            Invoke("FinishInspectorResize", Field(window, "InspectorResizeHandle"), true);
            Invoke("DockInspector", Enum.Parse(dockType, "Bottom"));
            await Settle(panel);
            if (Field(window, "_inspectorDockPosition").ToString() != "Bottom") Issue("Docking did not recover after interruption.");
            Results.Add(new { name = Case, width = N(panel, "ActualWidth"), height = N(panel, "ActualHeight") });
        }

        Case = "inspector-closing-ignores-late-dock";
        SetField("_closeCleanupStarted", true);
        try
        {
            Invoke("DockInspector", Enum.Parse(dockType, "Left"));
            if (Field(window, "_inspectorDockPosition").ToString() != "Bottom")
                Issue("Late input modified layout during shutdown.");
        }
        finally { SetField("_closeCleanupStarted", false); }
        Results.Add(new { name = Case });
    }
}

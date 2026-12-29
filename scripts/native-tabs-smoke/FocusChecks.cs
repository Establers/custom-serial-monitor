using System.Collections;
using System.ComponentModel;

public static partial class StartupHook
{
    // Drive WinUI's native focus pipeline without moving the desktop pointer or
    // invoking the actions (disconnect, export, clear, TX, etc.) being visited.
    private static async Task CheckFocusTransfersAsync(object host, object first, object vm)
    {
        var group = Get(vm, "TabGroup");
        var second = Call(host, "OpenTab", Call(group, "NewTab"))!;
        var peer = Get(second, "Model");
        await Until(() => (bool)Field(second, "_isXtermReady"), "Second terminal ready");
        // A selection is not a structural change. It must not invalidate
        // readers of the window's ordered list of live serial sessions.
        var sessions = ((IEnumerable)Get(group, "Tabs")).GetEnumerator();
        Check(sessions.MoveNext() && sessions.Current == vm, "First tab in session order");
        Call(host, "Cycle", true);
        Check(Field(host, "_active") == first && Get(group, "Active") == vm, "Previous tab owns commands");
        Check(sessions.MoveNext() && sessions.Current == peer, "Selection preserved the session list");
        Call(host, "Cycle", false);
        Check(Field(host, "_active") == second && Get(group, "Active") == peer && !sessions.MoveNext(),
            "Next tab restored without replacing sessions");
        if (Field(host, "_captionInput") is not null)
        {
            var bar = Get(Get(host, "AppWindow"), "TitleBar");
            var original = Get(peer, "SelectedAppTheme");
            try
            {
                foreach (var theme in new[] { "Dark", "Light" })
                {
                    Set(peer, "SelectedAppTheme", Enum.Parse(original.GetType(), theme));
                    await Until(() => Get(Field(second, "Root"), "ActualTheme").ToString() == theme, "Active theme " + theme);
                    var expected = (bool)Get(Field(second, "_themeSettings"), "HighContrast") ? "UseDefaultAppMode" : theme;
                    await Until(() => Get(bar, "PreferredTheme").ToString() == expected, "Updated caption " + expected);
                    Call(host, "Cycle", true);
                    Call(host, "Cycle", false);
                    await Until(() => Get(bar, "PreferredTheme").ToString() == expected, "Caption after switching " + expected);
                }
            }
            finally { Set(peer, "SelectedAppTheme", original); }
        }
        await ConnectMock(vm);
        await ConnectMock(peer);
        var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        Call(host, "MoveTab", second, first, Enum.Parse(drop, "Right"), -1);
        Call(host, "ToggleTools");
        Call(second, "ShowLogSearch");
        Set(Get(peer, "Commands"), "CurrentCommandText", "unsubmitted draft");
        await Task.Delay(500);

        var tools = Field(first, "InspectorTabView");
        var footer = Field(first, "UpdateStatusButton");
        var visible = Enum.Parse(Xaml("Visibility"), "Visible");
        Set(footer, "Visibility", visible);
        var target = Field(second, "ToggleLogButton");
        CheckReplacedHoverTimer(target);
        var pointer = Enum.Parse(Xaml("FocusState"), "Pointer");
        var keyboard = Enum.Parse(Xaml("FocusState"), "Keyboard");
        var programmatic = Enum.Parse(Xaml("FocusState"), "Programmatic");
        var root = Get(first, "XamlRoot");
        var focused = Xaml("Input.FocusManager").GetMethods().Single(m =>
            m.Name == "GetFocusedElement" && m.GetParameters().Length == 1);
        var controlType = Xaml("Controls.Control");
        var parent = Xaml("Media.VisualTreeHelper").GetMethod("GetParent")!;
        var layout = Field(host, "_layout");
        bool CanVisit(object node)
        {
            if (!controlType.IsInstanceOfType(node) || !(bool)Get(node, "IsTabStop") ||
                !(bool)Get(node, "IsEnabled") || !(bool)Get(node, "IsLoaded") || (double)Get(node, "ActualWidth") <= 0)
                return false;
            // A collapsed ancestor (e.g. QuickBar in a split) can retain a
            // measured child whose own Visibility still says Visible.
            for (object? p = node; p is not null; p = parent.Invoke(null, [p]))
            {
                if (p == layout) return true;
                if (p.GetType().GetProperty("Visibility")?.GetValue(p) is { } state && !Equals(state, visible))
                    return false;
            }
            return false;
        }

        async Task Transfer(object origin, object destination, object state, string label)
        {
            Call(host, "Select", first);
            await Until(() => (double)Get(origin, "ActualWidth") > 0, "Visible source " + label);
            Check((bool)Call(origin, "Focus", programmatic)!, "Start on " + label);
            await Until(() => ReferenceEquals(focused.Invoke(null, [root]), origin), "Source focused " + label);
            await Task.Yield();
            Check((bool)Call(destination, "Focus", state)!, "Focus " + label);
            await Until(() => Field(host, "_active") == second, "Activate " + label);
            Check(Equals(Get(Field(second, "StatusFooter"), "Visibility"), visible) &&
                !Equals(Get(Field(first, "StatusFooter"), "Visibility"), visible) &&
                Equals(Get(Field(second, "InspectorPanel"), "Visibility"), visible),
                "Only the new group owns the shared UI " + label);
        }

        foreach (var item in (IEnumerable)Get(tools, "TabItems"))
        {
            Call(host, "Select", first);
            Set(tools, "SelectedItem", item);
            await Task.Delay(120);
            await Transfer(item, target, pointer, $"tool tab {Get(item, "Header")} to log toggle");
            Call(host, "Select", first);
            await Task.Delay(120);
            var field = Tree(Get(item, "Content")).FirstOrDefault(node =>
                (node.GetType().Name is "TextBox" or "ComboBox" or "CheckBox" or "Button") && CanVisit(node));
            if (field is not null)
                await Transfer(field, Field(second, "CommandTextBox"), keyboard, $"{Get(item, "Header")} control to TX");
        }

        var events = Field(first, "EventsTabViewItem");
        Set(tools, "SelectedItem", events);
        foreach (var name in new[] { "ConnectionToolbar", "SearchBar", "CommandsPanel" })
        {
            var candidates = Tree(Field(second, name)).Where(CanVisit).ToArray();
            Check(candidates.Length > 0, "Focusable controls in " + name);
            foreach (var control in candidates)
            {
                var label = $"{name} {control.GetType().Name} {Get(control, "Name")}";
                await Transfer(footer, control, pointer, "footer to " + label);
                await Transfer(events, control, keyboard, "panel to " + label);
            }
        }
        Call(host, "Select", first);
        FocusGroupControl(footer);
        FocusGroupControl(Field(second, "CommandTextBox"));
        await Task.Delay(150);
        Check(Field(host, "_active") == first, "Programmatic focus cannot retarget TX");
        FocusGroupControl(footer);
        Check((bool)Call(target, "Focus", pointer)! && (bool)Call(footer, "Focus", programmatic)!,
            "A newer focus request supersedes the pointer request");
        await Task.Delay(150);
        Check(Field(host, "_active") == first, "An outdated focus event cannot switch the group");

        var profileType = Field(host, "_sshProfiles").GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var profile = Activator.CreateInstance(profileType, "Focus", "board.invalid", 2222, "test", null)!;
        Call(host, "Select", second);
        Call(host, "OpenSsh", profile, null);
        var ssh = Field(host, "_active");
        var connect = Field(ssh, "_connect");
        await Until(() => CanVisit(connect), "Disconnected SSH toolbar ready");
        foreach (var input in new[] { pointer, keyboard })
        {
            Call(host, "Select", first);
            await Task.Delay(150);
            FocusGroupControl(footer);
            Check((bool)Call(connect, "Focus", input)!, $"Focus SSH using {input}");
            await Until(() => Field(host, "_active") == ssh, "SSH takes focus from the serial footer");
            Check(Field(ssh, "_connection") is null && Get(group, "Active") is null,
                "Focus alone neither starts SSH nor targets a serial port");
            Check((bool)Call(Field(first, "CommandTextBox"), "Focus", input)!, "Return from SSH to serial");
            await Until(() => Field(host, "_active") == first && Get(group, "Active") == vm,
                "Serial group is active again");
        }
        await InvokeAsync(host, "CloseTabAsync", ssh);
        Check((string)Get(Get(peer, "Commands"), "CurrentCommandText") == "unsubmitted draft" &&
            (int)Get(peer, "LastTxByteCount") == 0 && (int)Get(vm, "LastTxByteCount") == 0,
            "Focus never sends or clears a draft");

        await CheckSplitInspectorAsync(host, first, second);
        await CheckSlowLogOpenOnCloseAsync(host, first);
        await InvokeAsync(peer, "DisconnectAsync", CancellationToken.None);
        await InvokeAsync(vm, "DisconnectAsync", CancellationToken.None);
        Call(host, "Select", second);
        await CheckLateWindowCallbacksAsync(host, second, peer);
        Check(Field(host, "_active") == first, "Closing the active group retains its neighbor");
        CheckTimerFailureReport(first);
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Clean shutdown after focus transfers");
    }

    private static void CheckTimerFailureReport(object page)
    {
        // Use this process's disposable diagnostics directory and invoke the
        // real batch tick synchronously, so the test can catch the exception.
        var assembly = page.GetType().Assembly;
        var dispatcher = assembly.GetType("SerialMonitor.WinUI.Infrastructure.UiBatchDispatcher`1")!.MakeGenericType(typeof(int));
        var constructor = dispatcher.GetConstructors().Single();
        var arguments = constructor.GetParameters().Select(p => p.DefaultValue).ToArray();
        arguments[0] = Get(page, "DispatcherQueue");
        arguments[1] = TimeSpan.FromSeconds(30);
        var failure = new InvalidOperationException("Timer diagnostic probe");
        arguments[2] = (Action<IReadOnlyList<int>>)(_ => throw failure);
        using var batch = (IDisposable)constructor.Invoke(arguments);
        Call(batch, "Post", 1);
        try
        {
            Call(batch, "OnTick", Field(batch, "_timer"), null);
            throw new InvalidOperationException("Batch callback failure was swallowed");
        }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException == failure)
        {
            var diagnostics = assembly.GetType("SerialMonitor.WinUI.Infrastructure.RuntimeDiagnostics")!;
            var report = (string)diagnostics.GetMethod("ReadLastError")!.Invoke(null, null)!;
            Check(report.Contains(".OnTick") && report.Contains($"0x{failure.HResult:X8}") &&
                report.Contains(failure.Message) && report.Contains("DrainBatch"),
                "Timer recorded its source, HRESULT and managed stack before propagating the original failure");
        }
    }

    private static void CheckReplacedHoverTimer(object button)
    {
        var service = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("SerialMonitor.WinUI.Infrastructure.AppToolTipService")).First(t => t is not null)!;
        var key = service.GetField("StateProperty", System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var state = Call(button, "GetValue", key)!;
        Call(state, "StartTimer", TimeSpan.FromSeconds(10));
        var old = Field(state, "_timer");
        Call(state, "StartTimer", TimeSpan.FromSeconds(10));
        var current = Field(state, "_timer");
        Call(state, "OnTimerTick", old, null);
        Check(ReferenceEquals(current, Field(state, "_timer")) && (bool)Get(current, "IsRunning"),
            "A stale hover callback cannot stop its replacement");
        Call(state, "StopTimer");
    }

    private static async Task CheckLateWindowCallbacksAsync(object host, object page, object model)
    {
        var app = Get(host, "AppWindow");
        var tools = Field(page, "InspectorTabView");
        var tab = Field(page, "ProtocolTabViewItem");
        var protocol = Get(tab, "Content");
        Set(tools, "SelectedItem", tab);
        bool Running() => (bool)Get(Field(protocol, "_timer"), "IsRunning");
        await Until(() => (bool)Get(protocol, "IsLoaded") && Running(), "Protocol timer running");
        Set(tools, "SelectedItem", Field(page, "EventsTabViewItem"));
        await Until(() => !(bool)Get(protocol, "IsLoaded") && !Running(), "Protocol detached");
        // Replay callbacks already dispatched before the event was unsubscribed.
        Call(protocol, "Tabs_VisibilityChanged", tools, null);
        Check(!Running() && !(bool)Get(Get(model, "Protocol"), "IsVisible"), "Detached protocol remains idle");
        Set(tools, "SelectedItem", tab);
        await Until(Running, "Protocol timer resumes only after attachment");
        var presenter = Get(app, "Presenter");
        try
        {
            Call(presenter, "Minimize");
            await Until(() => (bool)Field(page, "_isWindowMinimized") && !Running(),
                "Minimize pauses the open page and protocol timer");
        }
        finally { Call(presenter, "Restore"); }
        await Until(() => !(bool)Field(page, "_isWindowMinimized") && Running(),
            "Restore resumes the open page and protocol timer");

        // Hold a real render at the append gate until its page has been released.
        var gate = (SemaphoreSlim)Field(page, "_xtermAppendGate");
        Check(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "Acquire append gate before closing");
        Task render;
        try
        {
            render = InvokeAsync(page, "SyncXtermFromVisibleLogAsync", false, "filter", 0L);
            Check(!render.IsCompleted, "Log redraw waiting for the append gate");
            await InvokeAsync(host, "CloseTabAsync", page);
            Check(Field(page, "_viewModel") is null, "Closed tab released its model");
        }
        finally { gate.Release(); }
        await render.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!await (Task<bool>)Call(model, "SetLogSaveDirectoryAsync", Path.GetDirectoryName(Output))!,
            "Late folder edit ignored after disposal");
        foreach (var callback in new[] { "ShowLogDestination_Click", "RestoreLogDirectory_Click",
            "ApplyHexGroupTimeout_Click", "ConnectionButton_Click", "SaveLogHistory_Click" })
            Call(page, callback, null, null);
        var batchType = model.GetType().Assembly.GetType("SerialMonitor.WinUI.ViewModels.LogTextBatch")!;
        Call(page, "RouteLiveXtermBatch", Activator.CreateInstance(batchType, "late", 0, 1, 1L, null));
        Call(page, "QueueOrDeferVisibleLogRerender", "filter");
        Check(!(bool)Field(page, "_fullXtermRerenderRunning"), "Closed tab ignores delayed RX and redraw");

        var remaining = Field(host, "_active");
        var minimized = (bool)Field(page, "_isWindowMinimized");
        for (var cycle = 0; cycle < 3; cycle++)
        {
            try
            {
                Call(presenter, "Minimize");
                await Until(() => (bool)Field(remaining, "_isWindowMinimized"), "Live neighbor minimized");
                Check((bool)Field(page, "_isWindowMinimized") == minimized, "Closed tab ignores minimize");
            }
            finally { Call(presenter, "Restore"); }
            await Until(() => !(bool)Field(remaining, "_isWindowMinimized"), "Live neighbor restored");
            Check(!Running(), "Closed protocol timer stays stopped after restore");
        }
        Call(page, "OnRootActualThemeChanged", null, null);
        foreach (var property in new[] { "FileLoggingEnabled", "IsSequenceRunning", "ConnectionStateText", "SelectedAppTheme" })
            Call(page, "OnViewModelPropertyChanged", model, new PropertyChangedEventArgs(property));
        Call(page, "UpdateFileLoggingActionColor");
        Call(page, "UpdateSequenceStateVisuals");
        Call(model, "OnStatusTimerTick", Field(model, "_statusTimer"), null);
        Check(!Running() && !(bool)Get(Field(model, "_statusTimer"), "IsRunning"), "Closed timers stay stopped");
    }
}

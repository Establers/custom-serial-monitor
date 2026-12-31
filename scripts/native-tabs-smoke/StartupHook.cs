using System.Collections;
using System.Reflection;
using System.Text.Json;

// Runs in a separate app process, with a disposable profile and MOCK or SSH loopback only.
public static partial class StartupHook
{
    private static string Output => Environment.GetEnvironmentVariable("SERIAL_TABS_TEST_RESULT")!;
    private static readonly List<string> Checks = new();
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static object Field(object target, string name) => target.GetType().GetField(name, Members)!.GetValue(target)!;
    private static object Get(object target, string name) => target.GetType().GetProperty(name, Members)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name, Members)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethods(Members).Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);
    private static Task InvokeAsync(object target, string name, params object?[] args) => (Task)Call(target, name, args)!;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Checks.Add(name);
    }

    public static void Initialize()
    {
        AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
        _ = Task.Run(AttachAsync);
    }

    private static async Task AttachAsync()
    {
        try
        {
            const int attempts = 300;
            const int noInterface = unchecked((int)0x80004002);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.UI.Xaml.Application")).FirstOrDefault(t => t is not null);
                object? app;
                try { app = type?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null); }
                catch (TargetInvocationException ex) when (attempt + 1 < attempts &&
                    ex.InnerException is InvalidCastException { HResult: noInterface })
                {
                    // The projection can load before WinUI exposes Application.Current.
                    // Only this lookup may retry, within the existing startup deadline.
                    app = null;
                }
                var window = app?.GetType().GetField("_window", Members)?.GetValue(app);
                if (window is not null)
                {
                    var queue = Get(window, "DispatcherQueue");
                    var enqueue = queue.GetType().GetMethods().Single(m => m.Name == "TryEnqueue" && m.GetParameters().Length == 1);
                    Action callback = () => _ = RunAsync(window);
                    if (enqueue.Invoke(queue, [Delegate.CreateDelegate(enqueue.GetParameters()[0].ParameterType, callback.Target, callback.Method)]) is not true)
                        throw new InvalidOperationException("The window dispatcher rejected the test callback.");
                    return;
                }
                await Task.Delay(100);
            }
            throw new TimeoutException("Application did not start");
        }
        catch (Exception error) { Finish(error); }
    }

    private static void Finish(Exception? error = null)
    {
        File.WriteAllText(Output, JsonSerializer.Serialize(new { checks = Checks, error = error?.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(error is null ? 0 : 2);
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) { Checks.Add(message); return; }
            await Task.Delay(50);
        }
        throw new TimeoutException(message);
    }

    private static async Task ConnectMock(object model)
    {
        Set(model, "ShowMockTestPort", true);
        await (Task)model.GetType().GetMethod("RefreshPortsAsync", Type.EmptyTypes)!.Invoke(model, null)!;
        Set(model, "SelectedPort", "MOCK");
        Check((string)Get(model, "SelectedActualPortName") == "MOCK", "MOCK only");
        Call(Get(model, "ConnectCommand"), "Execute", new object?[] { null });
        await Until(() => (bool)Get(model, "IsConnected"), "Connected to MOCK");
    }

    private static object Sequence(object model, string text)
    {
        object New(string type) => Activator.CreateInstance(model.GetType().Assembly.GetType("SerialMonitor.WinUI.Models." + type)!)!;
        var sequence = New("CommandSequence");
        Set(sequence, "Name", "UART test");
        Set(sequence, "RepeatCount", 100);
        var step = New("CommandSequenceStep");
        Set(step, "CommandText", text);
        Set(step, "DelayAfterMs", 500);
        ((IList)Get(sequence, "Steps")).Add(step);
        return sequence;
    }

    private static Type Xaml(string type) => AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType("Microsoft.UI.Xaml." + type)).First(t => t is not null)!;

    private static IEnumerable<object> Tree(object node)
    {
        yield return node;
        var visual = Xaml("Media.VisualTreeHelper");
        var count = (int)visual.GetMethod("GetChildrenCount")!.Invoke(null, [node])!;
        for (var i = 0; i < count; i++)
        {
            var child = visual.GetMethod("GetChild")!.Invoke(null, [node, i])!;
            foreach (var nested in Tree(child)) yield return nested;
        }
    }

    private static object Dialog(object window) =>
        FindOpenDialog(window) ?? throw new InvalidOperationException("No open ContentDialog.");

    private static object? FindOpenDialog(object window)
    {
        var root = Get(Field(window, "Root"), "XamlRoot");
        var popups = (IEnumerable)Xaml("Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!.Invoke(null, [root])!;
        return popups.Cast<object>().SelectMany(p => Tree(Get(p, "Child")))
            .FirstOrDefault(node => Xaml("Controls.ContentDialog").IsInstanceOfType(node));
    }

    private static object Named(object dialog, string name) => Tree(dialog).First(node =>
        node.GetType().GetProperty("Name")?.GetValue(node)?.ToString() == name);

    private static async Task EditFormat(object dialog, bool custom)
    {
        var format = Named(dialog, "TabSerialFormat");
        Check(!(bool)Get(format, "IsExpanded") && Get(format, "Header").ToString()!.Contains(custom ? "8-N-1" : "7-E-2"),
            "UART summary reflects the current configuration");
        Set(format, "IsExpanded", true);
        await Task.Delay(270);
        Set(Named(dialog, "TabDataBits"), "SelectedItem", custom ? 7 : 8);
        Set(Named(dialog, "TabParity"), "SelectedIndex", custom ? 2 : 0);
        Set(Named(dialog, "TabStopBits"), "SelectedIndex", custom ? 2 : 0);
        Set(Named(dialog, "TabHandshake"), "SelectedIndex", custom ? 2 : 0);
        Check(Get(format, "Header").ToString()!.Contains(custom ? "7-E-2" : "8-N-1"), "UART summary follows draft edits");
        Set(format, "IsExpanded", false);
    }

    private static bool HasFormat(object configuration, bool custom) =>
        (int)Get(configuration, "DataBits") == (custom ? 7 : 8) &&
        Get(configuration, "Parity").ToString() == (custom ? "Even" : "None") &&
        Get(configuration, "StopBits").ToString() == (custom ? "Two" : "One") &&
        Get(configuration, "Handshake").ToString() == (custom ? "Rts" : "None");

    private static async Task SetUpTab(object host, object current, bool duplicate, bool connect)
    {
        var model = Field(current, "_viewModel");
        if (duplicate) Call(host, "Duplicate", current);
        else Call(host, "AddNew");
        await Task.Delay(450);
        var dialog = Dialog(current);
        var port = Named(dialog, "TabPort");
        Check(Get(dialog, "DefaultButton").ToString() == "Secondary", "Enter creates a tab without connecting");
        Check(!(bool)Get(dialog, "IsPrimaryButtonEnabled") && Get(port, "SelectedItem") is null,
            "A new tab requires an explicit port for connection");
        if (duplicate)
            Check(Equals(Get(Named(dialog, "TabBaud"), "SelectedItem"), Get(model, "SelectedBaudRate")),
                "Duplicate preselects the source tab's custom baud rate");
        Check(!Tree(dialog).Any(node => node.GetType().Name == "CheckBox"), "No item checklist in setup");
        if (connect)
        {
            Check((string)Get(model, "SelectedActualPortName") == "MOCK", "Only reuse a simulated port");
            Set(port, "SelectedItem", Get(model, "SelectedPort"));
            Set(Named(dialog, "TabBaud"), "SelectedItem", 57600);
            await EditFormat(dialog, true);
            await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Ready to connect a new tab");
            Confirm(dialog);
        }
        else Press(Named(dialog, "SecondaryButton"));
        await Until(() => Field(host, "_active") != current, "Tab created after confirmation");
        await Task.Delay(300);
    }

    private static void Confirm(object dialog)
    {
        var button = Tree(dialog).First(node => node.GetType().Name == "Button" && Get(node, "Name").ToString() == "PrimaryButton");
        Press(button);
    }

    private static async Task CheckConfirmationAsync(object window, string method, params object?[] args)
    {
        // Exercise only the confirmation prompt, without running the requested operation.
        var result = (Task<bool>)Call(window, method, args)!;
        await Task.Delay(450);
        var dialog = Dialog(window);
        Check(Get(dialog, "DefaultButton").ToString() == "Primary", $"{method} defaults to confirmation");
        Confirm(dialog);
        Check(await result, $"{method} returns confirmation");
    }

    private static void Press(object button)
    {
        var peer = Activator.CreateInstance(Xaml("Automation.Peers.ButtonAutomationPeer"), button)!;
        Call(peer, "Invoke");
    }

    private static async Task CheckSettings(object window, object model)
    {
        var inspector = Field(window, "InspectorTabView");
        var previous = Get(inspector, "SelectedItem");
        Set(inspector, "SelectedItem", Field(window, "SettingsTabViewItem"));
        var settings = Field(window, "SettingsForm");
        var form = Field(settings, "FormScrollViewer");
        await Until(() => (double)Get(form, "ViewportHeight") > 0, "Settings panel is visible");
        var sections = Field(settings, "WideSections");
        var pages = ((IEnumerable)Get(settings, "Sections")).Cast<object>().ToArray();
        Check(pages.Length == 5 && pages.Single(ShownInRow) == pages[0] &&
            Tree(pages[0]).Contains(Field(window, "TxEndingSelector")), "Settings opens on RX, TX and connection");
        var controls = Tree(form).ToArray();
        var selectors = controls.Where(n => n.GetType().Name == "ComboBox").ToArray();
        bool Offers(string source) => selectors.Any(n => ReferenceEquals(Get(n, "ItemsSource"), Get(model, source)));
        Check(Offers("RxLineEndingModes") && Offers("RxEncodingModes"), "RX ending and encoding remain in Settings");
        Check(Get(Field(window, "ConnectIcon"), "Visibility").ToString() == "Visible" &&
            Get(Field(window, "DisconnectIcon"), "Visibility").ToString() == "Collapsed",
            "Disconnected toolbar offers connect");
        Check(!new[] { "BaudRates", "DataBitOptions", "ParityModes", "StopBitsModes", "HandshakeModes",
            "RxDisplayModes" }.Any(Offers), "No duplicate UART or mode selectors in Settings");
        Check(!Tree(Field(window, "TxToolbarScrollViewer")).Any(n => n.GetType().Name == "ComboBox"),
            "TX prompt has no inline line-ending selector");
        Set(sections, "SelectedIndex", 1);
        Check(pages.Single(ShownInRow) == pages[1] && Tree(pages[1]).Contains(Field(window, "SerialLinesHeading")),
            "Serial control lines replace the connection form");
        foreach (var line in new[] { "Dtr", "Rts" })
        {
            var label = Get(model, line + "ControlText");
            var output = controls.Single(n => n.GetType().Name == "CheckBox" && Equals(Get(n, "Content"), label));
            var original = (bool)Get(output, "IsChecked");
            Set(output, "IsChecked", !original);
            Check((bool)Get(model, line + "Enable") != original, $"{line} still controls the disconnected tab");
            Set(output, "IsChecked", original);
        }
        Set(sections, "SelectedIndex", 0);
        var ending = selectors.Single(n => ReferenceEquals(Get(n, "ItemsSource"), Get(model, "TxLineEndingModes")));
        var index = (int)Get(ending, "SelectedIndex");
        Set(ending, "SelectedIndex", index == 0 ? 1 : 0);
        Check(Equals(Get(model, "SelectedTxLineEnding"), Get(ending, "SelectedItem")), "Settings changes the TX ending");
        Set(ending, "SelectedIndex", index);
        var follow = Field(window, "FollowLatestLogButton");
        var enabled = (bool)Get(follow, "IsChecked");
        Set(follow, "IsChecked", !enabled);
        Check((bool)Get(model, "IsAutoScrollEnabled") != enabled, "Log toolbar toggles auto-scroll");
        Set(follow, "IsChecked", enabled);
        Set(inspector, "SelectedItem", previous);
    }

    private static async Task CheckToolbars(object host, object window, object model)
    {
        object Control(string name) => Field(window, name);
        double Size(string name, string key = "ActualHeight") => (double)Get(Control(name), key);
        bool Visible(string name) => Get(Control(name), "Visibility").ToString() == "Visible";
        var appWindow = Get(window, "AppWindow");
        var root = Get(Control("Root"), "XamlRoot");
        var scale = (double)Get(root, "RasterizationScale");
        async Task Resize(int width, int height)
        {
            Call(appWindow, "Resize", new Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
            await Task.Delay(300);
        }

        Check(!Visible("SearchBar"), "Inactive search consumes no row");
        Check((string)Get(Control("TxDestination"), "Text") == ">", "Single-pane TX uses a shell prompt");
        Check(Visible("DisconnectIcon") && !Visible("ConnectIcon") && !Visible("CancelReconnectIcon"),
            "Connected toolbar offers disconnect");
        var summary = (string)Get(Control("ConnectionStateTextBlock"), "Text");
        Check(Visible("ConnectedIndicator") && summary == (string)Get(model, "ConnectionStateText") &&
            summary.EndsWith($" · {Get(model, "SelectedPort")} · {Get(model, "SelectedBaudRate"):N0} bps"),
            "Connected summary identifies the state, port and baud rate");
        var getName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
        var getTip = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.AppToolTipService")!
            .GetMethod("GetToolTip")!;
        foreach (var name in new[] { "TabConnectionAction", "ToggleLogButton", "ExportLogButton", "OpenSearchButton" })
        {
            var action = Control(name);
            Check(!string.IsNullOrWhiteSpace(getName.Invoke(null, [action])?.ToString()) &&
                !string.IsNullOrWhiteSpace(getTip.Invoke(null, [action])?.ToString()) &&
                (double)Get(action, "ActualWidth") == 24 && (double)Get(action, "ActualHeight") == 24,
                $"Named icon button with tooltip: {name}");
        }
        var overflows = new List<string>();
        foreach (var width in new[] { 1200, 900, 820, 610 })
        {
            await Resize(width, width == 1200 ? 800 : 600);
            if (width is 820 or 610)
            {
                await CaptureElementAsync(Get(Control("MainToolbar"), "Parent"), $"serial-connection-{width}.png");
                await CaptureElementAsync(Control("CommandsPanel"), $"serial-tx-{width}.png");
            }
            Check(Size("MainToolbar") <= (width < 800 ? 58 : 28), $"Connection toolbar at {width}");
            Check(!(bool)Get(Control("ConnectionStateTextBlock"), "IsTextTrimmed"), $"Port and baud rate visible at {width}");
            Check(Size("CommandsPanel") <= (width < 800 ? 64 : 34), $"TX toolbar at {width}");
            foreach (var name in new[] { "ConnectionToolbarScrollViewer", "TxToolbarScrollViewer" })
            {
                var scrollable = Size(name, "ScrollableWidth");
                var measurements = $"{name} at {width}: extent {Size(name, "ExtentWidth")}, " +
                    $"viewport {Size(name, "ViewportWidth")}, scrollable {scrollable}";
                if (scrollable < 1) Checks.Add(measurements);
                else overflows.Add(measurements);
            }
            Check(Size("CommandTextBox", "ActualWidth") >= 150 && Visible("InspectorResizeHandle"), $"Usable TX at {width}");
        }
        Check(overflows.Count == 0, "Connection and TX controls fit. " + string.Join(", ", overflows));
        await Resize(1200, 800);
        var console = Control("TerminalDirectInputMenuButton");
        Press(console);
        var presenter = await WaitForMenuAsync(console, "Console settings opened");
        await CaptureElementAsync(presenter, "serial-console-menu.png");
        CheckMenuRows(presenter, "Serial console");
        Call(Get(console, "Flyout"), "Hide");
        await Until(() => OpenMenu(console) is null, "Console settings closed");
        var inspector = Control("InspectorTabView");
        var previous = Get(inspector, "SelectedItem");
        Set(inspector, "SelectedItem", Control("EventsTabViewItem"));
        await Until(() => Size("EventTableHeader") > 0 && Size("ResetEventStatsButton") > 0,
            "Event headers and reset action are visible");
        var headings = Tree(Control("EventTableHeader")).Where(n => n.GetType().Name == "TextBlock").ToArray();
        Check(headings.Length == 8 && headings.All(t => (double)Get(t, "FontSize") == 11 && !(bool)Get(t, "IsTextTrimmed")),
            "All eight event headings fit at 11 DIP");
        Check(!Tree(Get(Control("ResetEventStatsButton"), "Parent")).Any(n => n.GetType().Name == "ComboBox"),
            "Event summary has no sort selector");
        Set(inspector, "SelectedItem", Control("SettingsTabViewItem"));
        var ending = Control("TxEndingSelector");
        await Until(() => (bool)Get(ending, "IsLoaded") && (bool)Get(ending, "IsEnabled"),
            "Connected Terminal can change TX ending from Settings");
        Set(ending, "IsDropDownOpen", true);
        var popups = Xaml("Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object[] DropdownRows() => ((IEnumerable)popups.Invoke(null, [root])!).Cast<object>()
            .SelectMany(p => Tree(Get(p, "Child"))).Where(n => n.GetType().Name == "ComboBoxItem").ToArray();
        await Until(() => DropdownRows().Any(row => (double)Get(row, "ActualHeight") > 0), "TX endings opened");
        var edge = Call(Tree(ending).Skip(1).First(), "FindName", "PopupBorder")!;
        Check(Get(edge, "Background").GetType().Name == "SolidColorBrush" &&
            Equals(Get(edge, "CornerRadius"), Get(presenter, "CornerRadius")), "TX dropdown matches menu surface");
        var rows = DropdownRows();
        Check(rows.All(row => (double)Get(row, "ActualHeight") is >= 23 and <= 26 &&
            !Tree(row).Any(node => node.GetType().Name == "FontIcon")), "TX dropdown uses compact rows without checkmarks");
        static Windows.UI.Color RowColor(object row) =>
            (Windows.UI.Color)Get(Get(Named(row, "LayoutRoot"), "Background"), "Color");
        var selectedRow = rows.Single(row => (bool)Get(row, "IsSelected"));
        var fill = RowColor(selectedRow);
        Check(fill.A > 0 && rows.Where(row => row != selectedRow).All(row => !RowColor(row).Equals(fill)),
            "TX dropdown highlights only the selected value");
        Set(ending, "IsDropDownOpen", false);
        await Until(() => DropdownRows().Length == 0, "TX endings closed");
        Set(inspector, "SelectedItem", previous);
        await CheckLogMenuAsync(Control("XtermLogWebView"), model);
        Call(host, "Cycle", true);
        var idlePage = Field(host, "_active");
        var idle = Field(idlePage, "_viewModel");
        var originalMode = Get(idle, "SelectedRxDisplayMode");
        var oldEnding = Get(idle, "SelectedTxLineEnding");
        var idleInspector = Field(idlePage, "InspectorTabView");
        var idlePrevious = Get(idleInspector, "SelectedItem");
        Set(idleInspector, "SelectedItem", Field(idlePage, "SettingsTabViewItem"));
        Set(idle, "SelectedRxDisplayMode", Enum.Parse(originalMode.GetType(), "Hex"));
        await Task.Delay(350);
        Check((double)Get(Field(idlePage, "MainToolbar"), "ActualHeight") is > 0 and <= 28 &&
              (double)Get(Field(idlePage, "ConnectionToolbarScrollViewer"), "ScrollableWidth") < 1,
              "HEX statistics fit on one line at 1200");
        Check(!(bool)Get(Field(idlePage, "TxEndingSelector"), "IsEnabled"), "HEX disables the TX ending");
        Set(idle, "SelectedRxDisplayMode", originalMode);
        Check(Equals(Get(idle, "SelectedTxLineEnding"), oldEnding), "Mode switch keeps the TX ending");
        Set(idleInspector, "SelectedItem", idlePrevious);
        Call(host, "Cycle", false);
        Press(Control("OpenSearchButton"));
        await Until(() => Visible("SearchBar") && Size("SearchTextBox") > 0, "Search opens on request");
        var focused = Xaml("Input.FocusManager").GetMethods().Single(m =>
            m.Name == "GetFocusedElement" && m.GetParameters().Length == 1);
        await Task.Delay(350);
        var focus = focused.Invoke(null, [root]);
        Check(ReferenceEquals(focus, Control("SearchTextBox")),
            $"Search gets keyboard focus (focused {focus?.GetType().Name}, search state {Get(Control("SearchTextBox"), "FocusState")})");
        Set(model, "SearchText", "PING");
        Call(host, "Cycle", false);
        var other = Field(host, "_active");
        Check(other != window && Get(Field(other, "SearchBar"), "Visibility").ToString() == "Collapsed",
            "Search visibility is per tab");
        Call(host, "Cycle", true);
        Check(Visible("SearchBar") && Get(model, "SearchText").ToString() == "PING", "Search retained across tabs");
        Press(Control("CloseSearchButton"));
        await Until(() => !Visible("SearchBar"), "Close search");
        Check(Get(model, "SearchText").ToString() == "PING", "Closing search retains the query");
        // Exercise the terminal -> WebView2 message -> WinUI focus path without sending system-wide keystrokes.
        var web = Get(Control("XtermLogWebView"), "CoreWebView2");
        await ((Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
            "document.dispatchEvent(new KeyboardEvent('keydown', {key:'f',code:'KeyF',ctrlKey:true,bubbles:true,cancelable:true}))")!).AsTask();
        await Until(() => Visible("SearchBar") && ReferenceEquals(focused.Invoke(null, [root]), Control("SearchTextBox")),
            "Ctrl+F in the terminal opens and focuses the search input");
        Check((int)Get(Control("SearchTextBox"), "SelectionLength") == 4, "Ctrl+F selects the retained query for replacement");
        Press(Control("CloseSearchButton"));
        await Until(() => !Visible("SearchBar"), "Dismiss search after Ctrl+F");
        await Task.Delay(250);
        var logHeight = Size("XtermLogWebView");
        var selected = Get(Control("InspectorTabView"), "SelectedItem");
        void CheckResizeHandle()
        {
            var handle = Control("InspectorResizeHandle");
            Check(Xaml("Controls.ToolTipService").GetMethod("GetToolTip")!.Invoke(null, [handle]) is null &&
                Xaml("Automation.AutomationProperties").GetMethod("GetHelpText")!.Invoke(null, [handle]) is string { Length: > 0 },
                "Inspector resize handle keeps accessible help without a tooltip");
        }
        void DoubleClick()
        {
            Call(window, "RegisterInspectorHandleClick", 1u, 50d, 10d);
            Call(window, "RegisterInspectorHandleClick", 1u, 50d, 10d);
        }
        Check(!Tree(Control("CommandsPanel")).Any(node => node.GetType().GetProperty("Name")?.GetValue(node)?.ToString()
            == "ToggleInspectorButton"), "No extra panel button");
        CheckResizeHandle();
        DoubleClick();
        await Until(() => !Visible("InspectorPanel") && Size("XtermLogWebView") > logHeight, "Double-click expands logs");
        Check(Visible("InspectorResizeHandle") && Size("InspectorResizeTrackGrip", "ActualWidth") >= 60, "Collapsed grip remains visible");
        CheckResizeHandle();
        DoubleClick();
        await Until(() => Visible("InspectorPanel") && Size("XtermLogWebView") <= logHeight + 1, "Double-click restores panel");
        CheckResizeHandle();
        Call(window, "CommitInspectorResize", 0d);
        await Until(() => !Visible("InspectorPanel"), "Dragging down hides the panel");
        Call(window, "CommitInspectorResize", 210d);
        await Until(() => Visible("InspectorPanel") && Math.Abs(Size("InspectorPanel") - 210) < 1, "Dragging up restores the panel");
        Check(ReferenceEquals(Get(Control("InspectorTabView"), "SelectedItem"), selected) &&
            Get(Get(model, "Commands"), "CurrentCommandText").ToString() == "my draft", "Panel preserves selection and unsent command");
    }

    private static string CheckLogIndicator(object host, object page, string expectedStatus)
    {
        var item = ((IDictionary)Field(host, "_items"))[page]!;
        var indicator = Named(Get(item, "Header"), "TabLogStatus");
        Check((string)Get(Field(page, "_viewModel"), "FileLoggingStatus") == expectedStatus,
            $"File logging status is {expectedStatus}");
        var visible = expectedStatus == "ON";
        var enabled = (bool)Get(Field(page, "_viewModel"), "FileLoggingEnabled");
        Check((string)Get(Field(page, "FileLoggingIcon"), "Glyph") == (enabled ? "\uE71A" : "\uE7C8"),
            $"Toolbar shows the logging action for {expectedStatus}");
        Check((string)Get(indicator, "Glyph") == "\uE7C8" &&
            Get(indicator, "Visibility").ToString() == (visible ? "Visible" : "Collapsed"),
            $"Recording icon is {(visible ? "visible" : "hidden")} for {expectedStatus}");
        var getName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
        return (string)getName.Invoke(null, [item])!;
    }

    private static async Task CheckLogBatchesAsync(object model)
    {
        var dispatcher = Field(model, "_logBatchDispatcher");
        var log = Get(model, "Log");
        var system = dispatcher.GetType().GetGenericArguments()[0].GetMethod("System")!;
        await Until(() => Number(model, "PendingVisualLineCount") == 0, "Idle log queue before burst");
        // Drive each tick synchronously. Foreground bursts are split across two ticks,
        // pressure may combine them, and slow formatting can exhaust the time budget.
        var before = Number(log, "DisplayedLineCount");
        for (var i = 0; i < 200; i++)
            Call(dispatcher, "Post", system.Invoke(null, [$"Short {i}"]));
        var pending = 200L;
        while (pending > 0)
        {
            var pressure = Number(dispatcher, "PressureBatchCount");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Call(dispatcher, "OnTick", null, null);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            var reduced = Number(dispatcher, "PressureBatchCount") > pressure;
            var limit = pending == 200 && !reduced && !(bool)Get(dispatcher, "IsBackground") ? 100 : pending;
            var left = Number(model, "PendingVisualLineCount");
            var drained = pending - left;
            Check(drained > 0 && drained <= limit && Number(log, "DisplayedLineCount") == before + 200 - left,
                $"Burst tick displayed {drained} with {left} still queued (limit {limit})");
            Check(drained == limit || elapsed.TotalMilliseconds >= (reduced ? 1.5 : 3),
                "Only the formatting time budget can defer a short row");
            pending = left;
        }
        var tail = ((IEnumerable)Call(log, "GetRetainedLinesSnapshot")!).Cast<object>().TakeLast(200);
        Check(tail.Select(row => (string)Get(row, "Text")).SequenceEqual(Enumerable.Range(0, 200).Select(i => $"Short {i}")),
            "All 200 short rows retained in order without duplicates");
        Call(dispatcher, "Post", system.Invoke(null, [new string('X', 33_000)]));
        for (var i = 0; i < 199; i++)
            Call(dispatcher, "Post", system.Invoke(null, [$"After long line {i}"]));
        Call(dispatcher, "OnTick", null, null);
        Check(Number(model, "PendingVisualLineCount") == 199, "One oversized item advances without draining the next");
        await Until(() => Number(model, "PendingVisualLineCount") == 0, "Short lines drain after the long line");
    }

    private static async Task CheckRetentionOnSwitchAsync(object host, object page)
    {
        var model = Field(page, "_viewModel");
        var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
        async Task<string> FirstRow() => await ((Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
            "terminal.buffer.active.getLine(0).translateToString(true)")!).AsTask();

        // Hide the disconnected test tab while the last legal data row is in flight.
        var text = string.Concat(Enumerable.Range(10000, 2000).Select(id => $"\u001b]777;{id}\aRow {id}\r\n"));
        var generation = Field(page, "_xtermRenderGeneration");
        var append = (Task<bool>)Call(page, "ExecuteXtermAppendScriptAsync", text, false, generation, 10001L)!;
        Call(host, "Cycle", false);
        Check(await append && !(bool)Get(model, "XtermNeedsFullRerenderAfterRestore"),
            "A tab switch at row 2000 keeps the retention marker in the same acknowledged write");
        Call(host, "Select", page);
        Check(await FirstRow() == "\"Row 10001\"", "The retained range starts at the requested row");
        var before = (long)Get(model, "XtermAppendedLineCount");
        Check(await (Task<bool>)Call(page, "ExecuteXtermAppendScriptAsync", "", false, generation, 10002L)! &&
            await FirstRow() == "\"Row 10002\"" && (long)Get(model, "XtermAppendedLineCount") == before,
            "A standalone retention marker trims the terminal without counting a data row");
    }

    private static async Task CheckLiveTabRestoreAsync(object host, object first, object second)
    {
        // The inactive page may still owe its initial WebView snapshot.
        Call(host, "Select", second);
        var peer = Field(second, "_viewModel");
        await Until(() => (bool)Field(second, "_isXtermReady") && !(bool)Get(peer, "XtermNeedsFullRerenderAfterRestore") &&
            !(bool)Field(second, "_fullXtermRerenderRunning"), "Peer has an initial snapshot");
        Call(host, "Select", first);
        var pages = new[] { first, second };
        foreach (var page in pages)
        {
            var model = Field(page, "_viewModel");
            Check((string)Get(model, "SelectedActualPortName") == "MOCK", "Stress only simulated ports");
            Set(model, "SelectedMockStressLinesPerSecond", 3000);
            Set(model, "SelectedMockStressBurstSize", 150);
            await InvokeAsync(model, "StartMockStressAsync");
        }

        // Cross the restore overlay threshold while the other tab keeps writing.
        await Until(() => (int)Get(Field(second, "_viewModel"), "SuspendedXtermPendingLineCount") > 4500,
            "Buffered enough hidden lines for a multi-batch restore");
        for (var i = 0; i < 12; i++)
        {
            Call(host, "Cycle", false);
            await Task.Delay(120);
        }
        foreach (var page in pages) await InvokeAsync(Field(page, "_viewModel"), "StopMockStressAsync");

        // A successful host counter alone cannot detect gaps inside xterm's buffer.
        foreach (var page in pages)
        {
            Call(host, "Select", page);
            var model = Field(page, "_viewModel");
            var generated = (long)Get(model, "MockGeneratedLineCount");
            var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
            var result = "";
            for (var retry = 0; retry < 60; retry++)
            {
                await Task.Delay(100);
                result = await ((Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", """
                    (() => {
                        const lines = terminal.buffer.active;
                        let count = 0;
                        for (let i = 0; i < lines.length; i++) {
                            const match = lines.getLine(i).translateToString(true).match(/\b(\d{6,}) (?:INFO|WARN|FAULT|ERROR) /);
                            if (match && Number(match[1]) !== ++count) return [count, Number(match[1])];
                        }
                        return count;
                    })()
                    """)!).AsTask();
                if (long.TryParse(result, out var displayed) && displayed == generated) break;
            }
            Check(generated > 4500 && long.TryParse(result, out var count) && count == generated,
                $"Terminal displays all {generated} MOCK lines in order, result {result}");
            Check((long)Get(model, "XtermAppendErrorCount") == 0 &&
                (long)Get(model, "MockMissingSequenceCount") == 0, "No startup or tab-switch append errors");
        }
        Call(host, "Select", first);
    }

    private static async Task Capture(string name)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_TABS_CAPTURE") != name) return;
        File.WriteAllText(Output + ".ready", name);
        await Task.Delay(1500);
    }

    private static async Task RunAsync(object window)
    {
        try
        {
            var host = Field(window, "_host");
            var a = Field(window, "_viewModel");
            var path = (string)Get(a, "CurrentProfilePath");
            Check(path.StartsWith(Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests"), StringComparison.OrdinalIgnoreCase),
                "Temporary test profile");
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_SFTP_PROGRESS") == "1")
            {
                await Until(() => (bool)Get(window, "IsLoaded"), "Window loaded");
                await CheckSftpProgressAsync(host);
                Finish();
                return;
            }
            // Start both SSH comparisons from a usable serial console on both builds.
            // Window.Loaded can still leave the first WebView2 initialization in flight.
            await Until(() => (bool)Field(window, "_isXtermReady"), "First terminal ready");
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_HEX_SCROLL") is { Length: > 0 } sample)
            {
                await CheckHexScrollAsync(host, window, a, sample);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_LOCAL") == "1")
            {
                await CheckLocalTerminalAsync(host, window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_CONSOLE") == "1")
            {
                await CheckConsoleTransitionsAsync(window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_COMMANDS") == "1")
            {
                await CheckHexAndQuickCommandsAsync(window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_LIVE") == "1")
            {
                await CheckLiveCadenceAsync(host, window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_STABILITY") == "1")
            {
                await CheckSerialStabilityAsync(host, window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_FOCUS") == "1")
            {
                await CheckFocusTransfersAsync(host, window, a);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_WORKBENCH") == "1")
            {
                await CheckWorkbenchAsync(host, window, a);
                Finish();
                return;
            }
            var grouped = Environment.GetEnvironmentVariable("SERIAL_TABS_GROUPS") == "1";
            if (grouped && Environment.GetEnvironmentVariable("SERIAL_TABS_SOAK_SECONDS") is null or "0")
            {
                await CheckTabGroupsAsync(host, window, path);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_SSH_SETUP") is "Before" or "After")
            {
                await CaptureSshSetupAsync(host, window, Environment.GetEnvironmentVariable("SERIAL_TABS_SSH_SETUP") == "After");
                Finish();
                return;
            }
            var sshCommands = Environment.GetEnvironmentVariable("SERIAL_TABS_SSH_COMMANDS");
            if (sshCommands == "Retry")
            {
                await CheckSshRetriesAsync(host, window, a);
                Finish();
                return;
            }
            if (sshCommands is "Before" or "After" or "Split")
            {
                await CheckSshCommandsAsync(host, window, sshCommands != "Before");
                Finish();
                return;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("SERIAL_TABS_SOAK_SECONDS"), out var seconds) && seconds > 0)
            {
                await RunSoakAsync(host, window, seconds, int.Parse(Environment.GetEnvironmentVariable("SERIAL_TABS_SOAK_RATE")!), grouped);
                Finish();
                return;
            }
            if (Environment.GetEnvironmentVariable("SERIAL_TABS_PROFILE_CHECKS") == "1")
            {
                await CheckTabProfilesAsync(host, window, a, path);
                Finish();
                return;
            }
            Set(Get(a, "SerialTab"), "Alias", "메인보드");
            var portAction = Field(window, "ConnectionSettingsButton");
            Check(Tree(portAction).Contains(Field(window, "ConnectionStateTextBlock")) &&
                !ShownInRow(Field(window, "ConnectedIndicator")) &&
                string.IsNullOrWhiteSpace((string?)Get(a, "SelectedPort")), "Port prompt is a button on a blank tab");
            Press(portAction);
            await Task.Delay(450);
            var portDialog = Dialog(window);
            Check((bool)Get(Named(portDialog, "TabPort"), "IsEnabled") && !(bool)Get(a, "IsConnected"),
                "Pressing the prompt opens the port chooser without connecting");
            Call(portDialog, "Hide");
            await Until(() => !(bool)Get(window, "HasDialog"), "Port chooser closed");
            await CheckConfirmationAsync(window, "ConfirmDeleteAsync", "빠른 명령 삭제", "‘상태 조회’ 명령을 삭제할까요?");
            await CheckConfirmationAsync(window, "ConfirmProfileResetAsync");
            await CheckConfirmationAsync(window, "ShowDisconnectConfirmationAsync");
            var log = Path.Combine(Path.GetDirectoryName(Output)!, "logs");
            Directory.CreateDirectory(log);
            await InvokeAsync(a, "SetLogSaveDirectoryFromPickerAsync", log);
            Check((string)Get(a, "LogSaveDirectory") == log, "Isolated file destination");
            var off = CheckLogIndicator(host, window, "OFF");
            await InvokeAsync(a, "ToggleFileLoggingAsync");
            var pending = CheckLogIndicator(host, window, "WAITING");
            Check(pending != off, "The accessible tab name distinguishes pending from off");
            Set(a, "SelectedBaudRate", 1_000_000);
            await ConnectMock(a);
            Call(Get(a, "Commands"), "AddToHistory", "first only", null);
            Set(Get(a, "Commands"), "CurrentCommandText", "my draft");
            Check((bool)Call(a, "AddCommandSequence", Sequence(a, "PING"))!, "Add shared sequence");
            await Until(() => (bool)Get(a, "FileLoggingActive"), "File recording");
            await CheckSshTabAsync(host, window, a);
            var saving = CheckLogIndicator(host, window, "ON");
            Set(a, "FileLoggingWhileViewPaused", false);
            await InvokeAsync(a, "ToggleLogRenderingPauseAsync");
            var paused = CheckLogIndicator(host, window, "PAUSED");
            Check(paused != saving, "The accessible tab name distinguishes file pause from recording");
            Set(a, "FileLoggingWhileViewPaused", true);
            Check(CheckLogIndicator(host, window, "ON") == saving, "Pausing only the view still shows saving");
            await InvokeAsync(a, "ToggleLogRenderingPauseAsync");
            Call(Get(a, "RunCommandSequenceCommand"), "Execute", new object?[] { null });
            await Until(() => (bool)Get(a, "IsSequenceRunning"), "Running before clone");
            Call(host, "AddNew");
            await Task.Delay(450);
            var cancelled = Dialog(window);
            Set(Named(cancelled, "TabBaud"), "SelectedItem", 9600);
            Call(cancelled, "Hide");
            await Task.Delay(350);
            Check(Field(host, "_active") == window && ((IList)Get(Get(a, "TabGroup"), "Tabs")).Count == 1 &&
                (int)Get(a, "SelectedBaudRate") != 9600, "Cancel creates no tab and leaves live baud unchanged");
            await SetUpTab(host, window, duplicate: true, connect: false);
            var second = Field(host, "_active");
            var b = Field(second, "_viewModel");
            Check(a != b && Get(a, "TabGroup") == Get(b, "TabGroup"), "Separate sessions in one window");
            Check(Get(Get(a, "PluginControl"), "InstanceId").ToString() != Get(Get(b, "PluginControl"), "InstanceId").ToString(),
                "Distinct automation targets");
            Check(!(bool)Get(b, "FileLoggingEnabled") && !(bool)Get(b, "IsSequenceRunning") && !(bool)Get(b, "IsConnected"),
                "Duplicate starts stopped");
            Check(((ICollection)Get(Get(b, "Commands"), "CommandHistory")).Count == 0, "Duplicate starts with empty history");
            Check(Get(Get(a, "SerialTab"), "Id").ToString() != Get(Get(b, "SerialTab"), "Id").ToString(), "Duplicate alias with distinct identity");
            Set(Get(b, "SerialTab"), "Alias", "센서");
            await ConnectMock(b);
            Check((int)Get(b, "SelectedBaudRate") == 1_000_000 &&
                (int)Get(Get(Field(b, "_serialService"), "AppliedConfiguration"), "BaudRate") == 1_000_000,
                "Duplicated tab connects to MOCK with the custom baud rate");
            Set(Get(b, "Commands"), "CurrentCommandText", "other draft");
            var target = ((IEnumerable)Get(b, "CommandSequences")).Cast<object>().Single(s => Get(s, "Name").ToString() == "UART test");
            Set(b, "SelectedCommandSequence", target);
            Set(a, "AutoTriggersArmed", true);
            Check((bool)Call(b, "ReplaceSelectedCommandSequence", target, Sequence(b, "UPDATED"))!, "Edit during another tab's run");
            Check(!(bool)Get(a, "AutoTriggersArmed"), "Shared edit disarms later triggered sends");
            var updated = ((IEnumerable)Get(a, "CommandSequences")).Cast<object>().Single(s => Get(s, "Name").ToString() == "UART test");
            Check((string)Get(((IList)Get(updated, "Steps"))[0]!, "CommandText") == "UPDATED", "Next run uses edited steps");
            await SetUpTab(host, second, duplicate: false, connect: true);
            var third = Field(host, "_active");
            // Simulate the interval before the driver opens. Never request a physical connection.
            var idle = Field(third, "_viewModel");
            await Until(() => (bool)Get(idle, "IsConnected"), "New tab connects immediately on request");
            Check((string)Get(idle, "SelectedActualPortName") == "MOCK" && (int)Get(idle, "SelectedBaudRate") == 57600,
                "New connection uses chosen settings");
            var serial = Field(idle, "_serialService");
            Check(HasFormat(Get(serial, "AppliedConfiguration"), true), "First connection already uses the requested UART format");
            await Until(() => (bool)Field(third, "_isXtermReady"), "New tab terminal ready");
            Check((long)Get(idle, "XtermAppendErrorCount") == 0, "Immediate connection avoids premature append errors");
            var connection = (int)Get(idle, "ConnectionRevision");
            Press(Field(third, "ConnectionSettingsButton"));
            await Task.Delay(480);
            var serialDialog = Dialog(third);
            Check(Get(serialDialog, "DefaultButton").ToString() == "Primary", "Enter applies live port settings");
            await EditFormat(serialDialog, false);
            Set(Named(serialDialog, "TabBaud"), "SelectedItem", 115200);
            Check(HasFormat(Get(serial, "AppliedConfiguration"), true), "Editing a live format has no immediate effect");
            Confirm(serialDialog);
            await Until(() => !(bool)Get(third, "HasDialog") && (int)Get(idle, "SelectedBaudRate") == 115200,
                "The connected port label opens live settings without disconnecting");
            Check(HasFormat(Get(serial, "AppliedConfiguration"), false) && (int)Get(idle, "SelectedBaudRate") == 115200 &&
                (int)Get(idle, "ConnectionRevision") == connection, "Apply speed and framing together without reconnecting");
            await InvokeAsync(idle, "DisconnectAsync", CancellationToken.None);
            await CheckSettings(third, idle);
            Check((string)Get(idle, "LogSaveDirectory") == log && (string)Get(b, "LogSaveDirectory") == log,
                "New and duplicate tabs inherit the log folder");
            Set(idle, "LogFileName", "shared.log");
            Set(b, "LogFileName", "SHARED.log");
            await InvokeAsync(idle, "ToggleFileLoggingAsync");
            await InvokeAsync(b, "ToggleFileLoggingAsync");
            Check((bool)Get(idle, "FileLoggingEnabled") && !(bool)Get(b, "FileLoggingEnabled") &&
                (long)Get(b, "LogToggleErrorCount") > 0 && !string.IsNullOrEmpty((string)Get(b, "LastLogFileActionError")),
                "A pending log blocks the peer and explains the conflict in its Log panel");
            await Until(() => (bool)Get(b, "CanExportLogHistory"), "Peer has history to export");
            var sharedPath = Path.Combine(log, "shared.log");
            var previousErrors = (long)Get(b, "LogFileActionErrorCount");
            Func<string, Task<string?>> selectShared = _ => Task.FromResult<string?>(sharedPath);
            await InvokeAsync(b, "ExportLogHistoryAsync", selectShared);
            Check(!File.Exists(sharedPath) && (long)Get(b, "LogFileActionErrorCount") > previousErrors,
                "Export respects another tab's pending destination");
            await InvokeAsync(idle, "ToggleFileLoggingAsync");
            await InvokeAsync(b, "ToggleFileLoggingAsync");
            Check((bool)Get(b, "FileLoggingActive") && File.Exists(sharedPath),
                "Canceling a pending log releases its path");
            Set(idle, "LogFileName", "shared_001.log");
            await InvokeAsync(idle, "ToggleFileLoggingAsync");
            var otherWriter = Field(b, "_fileLogWriter");
            Set(otherWriter, "MaximumFileSizeBytes", 1L);
            await Until(() => File.Exists(Path.Combine(log, "shared_001_dup001.log")),
                "Size rotation skips another tab's pending file");
            Set(otherWriter, "MaximumFileSizeBytes", 0L);
            Check(!File.Exists(Path.Combine(log, "shared_001.log")), "Pending destination remains available");
            await InvokeAsync(idle, "ToggleFileLoggingAsync");
            var group = Get(a, "TabGroup");
            Set(idle, "OpeningSerialPort", "COM251");
            Check(ReferenceEquals(Call(group, "PortOwner", a, "com0251"), idle), "In-progress open reserves the port");
            Set(idle, "OpeningSerialPort", null!);
            Check(Call(group, "PortOwner", a, "COM251") is null, "Failed open releases the port");
            await CheckRetentionOnSwitchAsync(host, third);
            var layoutErrors = (long)Get(idle, "XtermLayoutErrorCount");
            var sync = InvokeAsync(third, "SyncXtermScrollbackSizeAsync");
            Set(idle, "MaxVisibleLogLines", 30000);
            await sync;
            await Until(() => (int)Get(idle, "LastAppliedXtermScrollbackSize") == 30000, "Latest scrollback limit applied");
            Check((long)Get(idle, "XtermLayoutErrorCount") == layoutErrors,
                "A smaller limit during restore does not report the old limit as a layout error");
            Call(host, "Cycle", false);
            Check(Field(host, "_active") == window, "Upper tabs wrap");
            await Task.Delay(3000);
            Check((long)Get(Get(a, "Log"), "RetainedMemoryByteLimit") == 384L * 1024 * 1024 / 3, "One screen log budget");
            var prior = (long)Get(Get(b, "Log"), "DisplayedLineCount");
            await Until(() => (long)Get(Get(b, "Log"), "DisplayedLineCount") > prior, "Hidden tab keeps receiving");
            await CheckLiveTabRestoreAsync(host, window, second);
            var rules = (IList)Get(a, "LogRules");
            var peerRule = ((IList)Get(b, "LogRules"))[0]!;
            var switches = new[] { "Enabled", "UseForEvent", "UseForHighlight", "UseAsViewFilter", "CaseSensitive" };
            foreach (var key in switches) Set(rules[0]!, key, !(bool)Get(peerRule, key));
            Call(a, "UpdateRuleOptionsInTab", rules[0]);
            var localEdit = Call(rules[0]!, "Clone")!;
            Set(localEdit, "SoundNotificationEnabled", !(bool)Get(peerRule, "SoundNotificationEnabled"));
            Set(a, "SelectedLogRule", rules[0]!);
            Set(b, "AutoTriggersArmed", true);
            Check((bool)Call(a, "ReplaceSelectedLogRule", localEdit)! && (bool)Get(b, "AutoTriggersArmed") &&
                (bool)Get(peerRule, "SoundNotificationEnabled") != (bool)Get(localEdit, "SoundNotificationEnabled"),
                "Local dialog checkbox edit leaves the peer armed and unchanged");
            Set(b, "AutoTriggersArmed", false);
            var edit = Call(peerRule, "Clone")!;
            Set(edit, "Name", "Shared rule");
            Set(b, "SelectedLogRule", peerRule);
            Check((bool)Call(b, "ReplaceSelectedLogRule", edit)!, "Edit shared rule");
            Check(Get(rules[0]!, "Name").ToString() == "Shared rule" &&
                switches.All(key => (bool)Get(rules[0]!, key) != (bool)Get(edit, key)), "Local switches survive shared edits");
            Set(b, "SelectedAppTheme", Get(a, "SelectedAppTheme"));
            Set(a, "XtermFontSize", 14);
            Check((int)Get(b, "XtermFontSize") == 14, "Shared font");
            Set(a, "XtermFontSize", 13);
            Check((bool)Get(a, "IsSequenceRunning") && (bool)Get(a, "FileLoggingActive"), "Background sequence and file recording");
            Check(Get(Get(a, "Commands"), "CurrentCommandText").ToString() == "my draft", "Draft preserved");
            await Capture("tabs");
            await CheckToolbars(host, window, a);
            var closing = InvokeAsync(host, "CloseTabAsync", window);
            await Task.Delay(500);
            var dialog = Dialog(window);
            Check(Get(dialog, "DefaultButton").ToString() == "Primary", "Enter confirms closing a busy tab");
            var message = Get(dialog, "Content").ToString()!;
            Check(message.Contains("시퀀스") && message.Contains("파일 기록"), "Close lists running work");
            await Capture("close");
            Call(dialog, "Hide");
            await closing;
            Check((bool)Get(a, "IsConnected") && (bool)Get(a, "IsSequenceRunning") && (bool)Get(a, "FileLoggingActive"), "Cancel leaves tasks intact");
            closing = InvokeAsync(host, "CloseTabAsync", window);
            await Task.Delay(500);
            Confirm(Dialog(window));
            await closing;
            Check(!(bool)Get(a, "IsConnected") && !(bool)Get(a, "IsSequenceRunning") && !(bool)Get(a, "FileLoggingActive"), "Confirmed tab shutdown");
            Check((bool)Get(b, "IsConnected") && (string)Get(Get(b, "Commands"), "CurrentCommandText") == "other draft", "Other connection and draft intact");
            var writer = Field(a, "_fileLogWriter");
            Check((long)Get(writer, "DurableLineCount") > 0 && Equals(Get(writer, "AcceptedLineCount"), Get(writer, "DurableLineCount")), "All accepted lines flushed");
            Check((bool)Get(b, "FileLoggingActive"), "Closing the first tab leaves the other writer running");
            await InvokeAsync(b, "ToggleFileLoggingAsync");
            Check((long)Get(otherWriter, "DurableLineCount") > 0 &&
                Equals(Get(otherWriter, "AcceptedLineCount"), Get(otherWriter, "DurableLineCount")) &&
                Directory.GetFiles(log, "shared*.log").All(file => !File.ReadAllText(file).Contains("PING")),
                "Second writer flushes only its own traffic");
            var captured = string.Join("", Directory.GetFiles(log, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            Check(captured.Contains("PING") && !captured.Contains("UPDATED"), "In-flight execution kept original payload");
            Call(host, "Reopen");
            var reopened = Field(host, "_active");
            var c = Field(reopened, "_viewModel");
            Check(!(bool)Get(c, "IsConnected") && !(bool)Get(c, "IsSequenceRunning") && !(bool)Get(c, "FileLoggingEnabled"), "Reopen inactive");
            Check(((ICollection)Get(Get(c, "Commands"), "CommandHistory")).Count > 0, "Reopen history");
            Set(c, "SelectedPort", "COM251");
            Check(((ICollection)Get(Get(c, "Commands"), "CommandHistory")).Count > 0, "Port switch retains tab history");
            await Until(() => (bool)Field(reopened, "_isXtermReady") && (double)Get(Field(reopened, "Root"), "ActualHeight") > 0,
                "Reopened tab is rendered");
            await CheckLogBatchesAsync(c);
            Press(Field(reopened, "ConnectionSettingsButton"));
            await Task.Delay(500);
            await Capture("options");
            var settingsDialog = Dialog(reopened);
            Check(Get(settingsDialog, "DefaultButton").ToString() == "Secondary", "Enter applies settings without connecting");
            var newBaud = Named(settingsDialog, "TabBaud");
            var mode = Named(settingsDialog, "TabMode");
            await EditFormat(settingsDialog, true);
            Set(newBaud, "SelectedItem", 9600);
            Set(mode, "SelectedItem", Enum.Parse(Get(c, "SelectedRxDisplayMode").GetType(), "Hex"));
            Call(settingsDialog, "Hide");
            await Until(() => !(bool)Get(reopened, "HasDialog") && !(bool)Get(c, "IsConnected"),
                "Cancelling settings from the disconnected port label keeps the port closed");
            Check(HasFormat(Get(c, "SerialConfiguration"), false), "Cancel preserves UART format");
            Check((int)Get(c, "SelectedBaudRate") != 9600 && !(bool)Get(c, "IsHexRxViewSelected"),
                "Cancelled mode and speed edits do not modify the terminal");
            Press(Field(reopened, "TabConnectionAction"));
            await Task.Delay(500);
            settingsDialog = Dialog(reopened);
            await EditFormat(settingsDialog, true);
            Set(Named(settingsDialog, "TabBaud"), "SelectedItem", 9600);
            Set(Named(settingsDialog, "TabMode"), "SelectedItem", Enum.Parse(Get(c, "SelectedRxDisplayMode").GetType(), "Hex"));
            Press(Named(settingsDialog, "SecondaryButton"));
            await Until(() => (int)Get(c, "SelectedBaudRate") == 9600 && (bool)Get(c, "IsHexRxViewSelected"),
                "Apply port settings without connecting");
            Check(!(bool)Get(c, "IsConnected") && (bool)Get(b, "IsConnected"), "Peer connection unchanged");
            Check(HasFormat(Get(c, "SerialConfiguration"), true) && HasFormat(Get(b, "SerialConfiguration"), false),
                "Disconnected tab saves its own format without changing the peer");
            Check(((IList)Get(c, "CommandSequences")).Count == 1 && ((IList)Get(b, "CommandSequences")).Count == 1,
                "All tabs see shared sequences");
            await InvokeAsync(host, "CloseTabAsync", third);
            await InvokeAsync(c, "SaveProfileAsync", true);
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            Check(json.RootElement.GetProperty("SerialTabs").GetArrayLength() == 2, "Profile saves two tabs");
            Check(json.RootElement.GetProperty("SavedCommands")[0].GetProperty("Name").GetString() == "ps" &&
                !json.RootElement.GetProperty("SerialTabs")[1].TryGetProperty("HiddenCommands", out _),
                "Quick commands are never hidden in individual tabs");
            await InvokeAsync(b, "DisconnectAsync", CancellationToken.None);
            await InvokeAsync(host, "ShutdownWindowAsync");
            Check((bool)Field(host, "_allowClose"), "Application shutdown completed");
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            var tabs = saved.RootElement.GetProperty("SerialTabs");
            Check(tabs.GetArrayLength() == 2, "Window close retains tabs");
            Check(tabs[0].GetProperty("Serial").GetProperty("DataBits").GetInt32() == 8 &&
                tabs[1].GetProperty("Serial").GetProperty("DataBits").GetInt32() == 7, "UART settings persist per tab");
            Check(tabs[1].GetProperty("Id").GetGuid() == saved.RootElement.GetProperty("SelectedSerialTabId").GetGuid(), "Selected tab persists");
            Check(!tabs[1].TryGetProperty("HiddenSequences", out _) &&
                saved.RootElement.GetProperty("CommandSequences").GetArrayLength() == 1, "Save all shared sequences");
            var keyId = Get(rules[0]!, "TabRuleId").ToString()!;
            Check(tabs[1].GetProperty("RuleOptions").GetProperty(keyId).GetProperty("Filter").GetBoolean() !=
                  tabs[0].GetProperty("RuleOptions").GetProperty(keyId).GetProperty("Filter").GetBoolean(),
                  "Filter switch persists independently");
            Check(tabs[1].GetProperty("History").GetProperty("CommandHistory").GetArrayLength() != 0, "Input history persists");
            Finish();
        }
        catch (Exception ex) { Finish(ex); }
    }
}

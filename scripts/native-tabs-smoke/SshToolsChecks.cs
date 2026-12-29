using System.Collections;
using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    private static async Task CaptureSshToolsAsync(object tab, object browser, object serial)
    {
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
        var format = Enum.Parse(capture.GetParameters()[0].ParameterType, "Png");
        async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
        var bar = Get(Get(Field(tab, "_connect"), "Parent"), "Parent");
        var files = Field(browser, "_list");
        Call(files, "SelectAll");
        Check(((Array)Call(browser, "Selection")!).Length == 2, "Extended selection includes files and folders");
        await CaptureElementAsync(bar, "ssh-tools.png");
        await CaptureElementAsync(Get(browser, "Panel"), "sftp.png");
        await CheckItemMenuAsync(browser, files);
        await CheckFilePanelAsync(browser, serial);
        await CheckTransfersAsync(browser, files, serial);
        await CheckRemoteEditorAsync(tab, browser, files, serial);
        await Task.Delay(250);
        await Script(@"terminal.reset();terminal.write('root@board:~# journalctl -u sensor -n 5\r\n' +
            '14:26:00 INFO  sensor service started\r\n14:26:01 WARN  i2c retry\r\n' +
            '14:26:03 ERROR sensor timeout\r\n14:26:04 DEBUG bus reset\r\n14:26:05 OK    sensor ready\r\nroot@board:~# ')");
        Press(Field(tab, "_find"));
        await Task.Delay(250);
        Check(await Script("!document.getElementById('find').hidden") == "true", "Toolbar opens terminal search");
        await Script("document.getElementById('query').value='sensor';document.getElementById('query').dispatchEvent(new Event('input'))");
        await Task.Delay(200);
        Check(await Script("terminal.getSelection() === 'sensor'") == "true", "Matched terminal output");
        var path = Field(browser, "_path");
        Check(await Script("document.querySelector('#query').parentElement.offsetHeight") == Get(path, "Height").ToString() &&
            await Script("parseFloat(getComputedStyle(document.querySelector('#query')).fontSize)") == Get(path, "FontSize").ToString(),
            "Terminal find input uses the compact SSH text field height and font size");
        Check(await Script("!!settings.findAccent && document.querySelector('#find').style.getPropertyValue('--field-accent') === settings.findAccent") == "true",
            "Terminal find input uses the native accent color");
        using var stream = new InMemoryRandomAccessStream();
        await (IAsyncAction)capture.Invoke(web, [format, stream])!;
        await WritePngAsync(stream, "ssh-sample.png");
        await CheckSshMenuAsync(Get(Field(tab, "_terminal"), "View"), Script);
        var originalSize = (int)Get(Field(serial, "_viewModel"), "XtermFontSize");
        Press(Get(((System.Collections.IList)Field(Field(tab, "_host"), "_bars"))[0]!, "Settings"));
        await Until(() => (bool)Get(tab, "HasDialog"), "The selected SSH tab opens its settings from the shared gear");
        Check((bool)Get(tab, "HasDialog"), "SSH settings open: " + Get(tab, "Status"));
        await Task.Delay(450);
        var dialog = Dialog(serial);
        Set(Named(dialog, "SshSize"), "SelectedIndex", 7);
        Set(Named(dialog, "SshAuto"), "IsChecked", true);
        Set(Named(dialog, "SshRetryInterval"), "SelectedIndex", 0);
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "ssh-settings.png");
        Confirm(dialog);
        await Until(() => (int)Get(Get(Field(tab, "_host"), "SshSettings"), "Size") == 17, "Saved SSH settings in host");
        await Task.Delay(350);
        Check(await Script("terminal.options.fontSize === 17") == "true" &&
            (int)Get(Field(serial, "_viewModel"), "XtermFontSize") == originalSize, "SSH size independent of serial settings");
    }

    private static object? ActionNamed(object menu, string name) =>
        ((IEnumerable)Get(menu, "Items")).Cast<object>().FirstOrDefault(x => (string)Get(x, "Name") == name);

    private static bool HasAction(object menu, string name) => ActionNamed(menu, name) is not null;

    private static object? OpenMenu(object anchor)
    {
        var popups = (IEnumerable)Xaml("Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!
            .Invoke(null, [Get(anchor, "XamlRoot")])!;
        return popups.Cast<object>().SelectMany(p => Tree(Get(p, "Child")))
            .FirstOrDefault(node => node.GetType().Name == "MenuFlyoutPresenter");
    }

    // A popup can be registered before its item containers are in the visual tree.
    private static async Task<object> WaitForMenuAsync(object anchor, string message)
    {
        object? presenter = null;
        await Until(() => (presenter = OpenMenu(anchor)) is not null && (double)Get(presenter, "ActualHeight") > 0 &&
            Tree(presenter).Any(node => node.GetType().Name == "TextBlock"), message);
        return presenter!;
    }

    private static void CheckMenuRows(object presenter, string name)
    {
        var rows = ((IEnumerable)Get(presenter, "Items")).Cast<object>()
            .Where(row => row.GetType().Name != "MenuFlyoutSeparator").ToArray();
        Check((double)Get(presenter, "ActualWidth") >= 207 && rows.Length > 0 &&
            rows.All(row => (double)Get(row, "ActualHeight") is >= 23 and <= 26 && (double)Get(row, "FontSize") == 13 &&
            !(bool)Get(Named(row, "TextBlock"), "IsTextTrimmed")), name + " uses compact, readable menu rows");
        var hasChecks = rows.Any(row => row.GetType().Name is "ToggleMenuFlyoutItem" or "RadioMenuFlyoutItem");
        Check(rows.All(row => Get(row, "Icon") is null), name + " has no leading command icons");
        var expectedLeft = 4 + 5 + (hasChecks ? 16 : 0); // Row margin, padding and optional check column.
        Check(rows.All(row =>
        {
            var transform = Call(Named(row, "TextBlock"), "TransformToVisual", row)!;
            var origin = (Point)Call(transform, "TransformPoint", new Point())!;
            return Math.Abs(origin.X - expectedLeft) <= 1;
        }), name + " reserves space for checks only in menus with checkable items");
    }

    // Right-click inside the test WebView only. No desktop mouse or clipboard access.
    private static async Task<object> WebMenuAsync(object view, double x, double y)
    {
        var web = Get(view, "CoreWebView2");
        foreach (var type in new[] { "mousePressed", "mouseReleased" })
            await (IAsyncOperation<string>)Call(web, "CallDevToolsProtocolMethodAsync", "Input.dispatchMouseEvent",
                JsonSerializer.Serialize(new { type, x, y, button = "right", clickCount = 1 }))!;
        return await WaitForMenuAsync(view, "WebView context menu opened");
    }

    private static void InvokeMenuAction(object menu, string name) =>
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), ActionNamed(menu, name)!)!, "Invoke");

    private static async Task CheckLogMenuAsync(object view, object model)
    {
        var enabled = (bool)Get(model, "IsAutoScrollEnabled");
        foreach (var expected in new[] { enabled, !enabled })
        {
            var menu = await WebMenuAsync(view, 80, 45);
            CheckMenuRows(menu, "Serial log");
            var copy = ActionNamed(menu, "copy")!;
            var marker = ActionNamed(menu, "quickMarker")!;
            Check((string)Get(copy, "KeyboardAcceleratorTextOverride") == "Ctrl+C" &&
                (string)Get(marker, "KeyboardAcceleratorTextOverride") == "Ctrl+M", "Log menu shows shortcut hints");
            Check(!(bool)Get(copy, "IsEnabled") && !(bool)Get(ActionNamed(menu, "searchSelected")!, "IsEnabled"),
                "Copy and search require a selection");
            var follow = ActionNamed(menu, "toggleAutoScroll")!;
            Check((bool)Get(follow, "IsChecked") == expected, "Native menu follows auto-scroll state");
            Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), follow)!, "Invoke");
            await Until(() => OpenMenu(view) is null && (bool)Get(model, "IsAutoScrollEnabled") != expected,
                "Log menu round trip toggles auto-scroll");
        }
    }

    private static async Task CheckSshMenuAsync(object view, Func<string, Task<string>> script)
    {
        async Task SelectAll(double x, double y, string test, string message)
        {
            var presenter = await WebMenuAsync(view, x, y);
            CheckMenuRows(presenter, "SSH");
            var actions = ((IEnumerable)Get(presenter, "Items")).Cast<object>().Select(item => (string)Get(item, "Name"));
            Check(actions.SequenceEqual(["copy", "paste", "selectAll", "clearScreen"]), "SSH menu includes local clear");
            var all = ActionNamed(presenter, "selectAll")!;
            Check(string.IsNullOrEmpty((string)Get(all, "KeyboardAcceleratorTextOverride")), "Ctrl+A stays with the shell");
            Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), all)!, "Invoke");
            await Until(() => OpenMenu(view) is null, "SSH menu dismissed");
            for (var i = 0; i < 40 && await script(test) != "true"; i++) await Task.Delay(50);
            Check(await script(test) == "true", message);
        }

        var point = JsonSerializer.Deserialize<double[]>(await script("""
            (() => {
              const input = document.getElementById('query');
              input.focus();
              input.setSelectionRange(0, 0);
              const rect = input.getBoundingClientRect();
              return [rect.left + 6, rect.top + 5];
            })()
            """))!;
        await SelectAll(point[0], point[1], """
            (input => input.value.length > 0 && input.selectionStart === 0 && input.selectionEnd === input.value.length)
              (document.getElementById('query'))
            """, "Select all in the search field selects the query");
        await script("document.getElementById('close').click(); terminal.clearSelection()");
        await SelectAll(116, 58, """
            terminal.getSelection().includes('journalctl -u sensor') && terminal.getSelection().includes('sensor ready')
            """, "Select all in the terminal selects the output from an empty selection");
        var clear = await WebMenuAsync(view, 116, 58);
        await CaptureElementAsync(clear, "ssh-clear.png");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), ActionNamed(clear, "clearScreen")!)!, "Invoke");
        await Until(() => OpenMenu(view) is null, "Clear menu closed");
        await Task.Delay(250);
        Check(await script("!terminal.hasSelection() && terminal.buffer.active.baseY === 0 && terminal.buffer.active.cursorY === 0") == "true",
            "Clear removed prior output and selection");
        var web = Get(view, "CoreWebView2");
        var original = int.Parse(await script("terminal.options.fontSize"));
        foreach (var direction in new[] { -1, 1 })
        {
            await (IAsyncOperation<string>)Call(web, "CallDevToolsProtocolMethodAsync", "Input.dispatchMouseEvent",
                JsonSerializer.Serialize(new { type = "mouseWheel", x = 110, y = 50, deltaX = 0, deltaY = direction * 120, modifiers = 2 }))!;
            var expected = direction < 0 ? original + 1 : original;
            for (int i = 0; i < 20 && await script("terminal.options.fontSize") != expected.ToString(); i++) await Task.Delay(60);
            Check(await script("terminal.options.fontSize") == expected.ToString() && await script("window.visualViewport.scale") == "1",
                $"Ctrl+wheel changes only the terminal font to {expected}");
        }
    }

    private static async Task CheckItemMenuAsync(object browser, object files)
    {
        var entry = Call(browser, "EntryAt", Call(files, "ContainerFromIndex", 1));
        var menu = Call(browser, "CreateMenu", entry)!;
        Check(((Array)Call(browser, "Selection")!).Length == 2 && HasAction(menu, "SftpDownload") &&
            HasAction(menu, "SftpCut") && !HasAction(menu, "SftpRename") && !HasAction(menu, "SftpPermissions") &&
            !HasAction(menu, "SftpEdit"),
            "Right-click keeps the multi-selection without single-item actions");
        var current = ActionNamed(menu, "SftpCurrent")!;
        Check(HasAction(current, "SftpNewFolder") && HasAction(current, "SftpUploadFiles") &&
            HasAction(current, "SftpUploadFolder") && HasAction(current, "SftpPaste"),
            "File rows expose current-folder actions even when the list is full");
        Call(files, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        await Task.Delay(200);
        PostSetupKey(0x5D, 0x5D); // Apps key, sent only to the test process.
        var presenter = await WaitForMenuAsync(files, "Keyboard opens the file context menu");
        Check(Named(presenter, "SftpDownload") is not null && Named(presenter, "SftpCurrent") is not null,
            "Keyboard menu targets the selection and offers the current folder");
        await CaptureElementAsync(presenter, "sftp-item-menu.png");
        CheckMenuRows(presenter, "SFTP");
        PostSetupKey(27, 1);
        await Until(() => OpenMenu(files) is null, "Escape closes the menu");

        Set(files, "SelectedIndex", 1);
        Call(files, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        await Task.Delay(200);
        PostSetupKey(0x5D, 0x5D);
        var single = await WaitForMenuAsync(files, "Open menu on device.json");
        Check(HasAction(single, "SftpRename"), "Single selection exposes rename");
        await CaptureElementAsync(single, "sftp-single-menu.png");
        CheckMenuRows(single, "SFTP file");
        Check(HasAction(single, "SftpPermissions"), "File menu offers permission editing");
        Check(HasAction(single, "SftpEdit"), "File menu opens a remote editor tab");
        PostSetupKey(27, 1);
        await Until(() => OpenMenu(files) is null, "Single file menu closed");
    }

    private static async Task CheckFilePanelAsync(object browser, object serial)
    {
        var root = Environment.GetEnvironmentVariable("SM_TEST_SSH_ROOT")!;
        var device = Directory.CreateDirectory(Path.Combine(root, "files", "device"));
        device.CreateSubdirectory("config");
        device.CreateSubdirectory("firmware");
        device.CreateSubdirectory("logs/board-a");
        device.CreateSubdirectory("scripts");
        foreach (var (name, bytes) in new[] { ("boot.log", 323),
            ("network.ini", 372), ("sensors.json", 2180), ("startup.sh", 902),
            ("telemetry.csv", 27988), ("uart-capture-2026-12-18-143200.log", 98762) })
        {
            var path = Path.Combine(device.FullName, name);
            await File.WriteAllBytesAsync(path, new byte[bytes]);
            File.SetLastWriteTime(path, new DateTime(2026, 12, 18, 14, 32, 0).AddMinutes(-bytes % 340));
        }
        foreach (var dir in device.GetDirectories())
            dir.LastWriteTime = new DateTime(2026, 12, 18, 14, 32, 0).AddMinutes(-dir.Name.Length * 7);

        var panel = Get(browser, "Panel");
        Set(panel, "Height", 412d);
        await InvokeAsync(browser, "Navigate", "/device", false);
        await Task.Delay(300);
        await CaptureElementAsync(panel, "sftp-device.png");
        var files = Field(browser, "_list");
        var parent = Field(browser, "_parent");
        var hint = Field(browser, "_dragHint");
        bool NoFileCount() => Get(hint, "Visibility").ToString() == "Collapsed" &&
            (double)Get(Get(hint, "Parent"), "ActualHeight") == 0;
        Check(NoFileCount(), "No item count or reserved footer space while browsing");
        var total = Field(browser, "_selectionInfo");
        var addressBar = Field(browser, "_path");
        var arrow = (Point)Call(Call(parent, "TransformToVisual", addressBar)!, "TransformPoint", new Point())!;
        Check((bool)Get(parent, "IsEnabled") && arrow.X < 0 && Math.Abs(arrow.Y) <= 1 &&
            Get(parent, "Parent") == Get(addressBar, "Parent"), "Parent arrow sits to the left of the remote path");
        var folder = Call(files, "ContainerFromIndex", 0)!;
        Check(Tree(folder).Any(node => node.GetType().Name == "FontIcon" && (string)Get(node, "Glyph") == "\uE76C"),
            "Remote folders use the explorer chevron");
        Check(Tree(panel).Count(node => node.GetType().Name == "TextBox") == 1,
            "Only the remote path field occupies the file panel");
        Check(Tree(panel).Any(node => node.GetType().Name == "TextBlock" && (string)Get(node, "Text") == "143200.log"),
            "Long file name preserves its timestamp and extension");
        void Select(int start, uint count) =>
            Call(files, "SelectRange", Activator.CreateInstance(Xaml("Data.ItemIndexRange"), start, count)!);
        Select(4, 3);
        Select(8, 1);
        object Row(int index) => Call(files, "ContainerFromIndex", index)!;
        string? DropOn(object element, HashSet<string>? moving = null)
        {
            var y = (double)Get(element, "ActualHeight") - 10;
            var point = Call(Call(element, "TransformToVisual", (object?)null)!, "TransformPoint", new Point(12, y));
            return (string?)Call(browser, "DestinationAt", point, moving, null);
        }
        var moving = new HashSet<string> { "/device/config", "/device/boot.log" };
        Check(DropOn(folder) == "/device/config" && DropOn(Row(4)) == "/device" &&
            DropOn(files) == "/device", "Explorer uploads target the hovered directory or current folder");
        Check(DropOn(folder, moving) is null && DropOn(Row(4), moving) is null &&
            DropOn(files, moving) is null, "Moves reject self, file rows and empty space");
        Check(DropOn(Row(2), moving) == "/device/logs" && DropOn(parent, moving) == "/",
            "Moves target the hovered folder or the parent arrow");
        Call(browser, "Highlight", Row(2));
        await CaptureElementAsync(panel, "sftp-drop-target.png");
        Call(browser, "Highlight", (object?)null);
        Check((double)Get(Named(Row(2), "DropTint"), "Opacity") == 0, "Drop highlight cleared");
        var source = Row(5);
        Call(browser, "EntryAt", source);
        Check(((Array)Call(browser, "Selection")!).Length == 4, "Dragging a selected row keeps the range and separate file");
        await CaptureElementAsync(panel, "sftp-selection.png");
        foreach (var index in new[] { 4, 5, 6, 7, 8 })
        {
            var row = Row(index);
            var tint = Named(row, "SelectionTint");
            Check((Get(tint, "Background") is not null) == (index != 7) &&
                Get(tint, "ActualHeight").Equals(Get(row, "ActualHeight")) &&
                Get(tint, "ActualWidth").Equals(Get(row, "ActualWidth")),
                $"Selection covers full rows without filling gaps: {index}");
        }
        Check(!Tree(source).Any(node => node.GetType().GetProperty("Name")?.GetValue(node) as string == "Indicator"),
            "No stripe beside a selected file");
        Check(Get(total, "Visibility").ToString() == "Visible" && ((string)Get(total, "Text")).Contains("4")
            && ((string)Get(total, "Text")).Contains("30.1 KiB"), "Four selected files show their combined size");
        Check(Call(browser, "DragPreview", source, 4) is null, "Batch drag has no selection count preview");
        Set(panel, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await CaptureElementAsync(panel, "sftp-selection-light.png");
        Call(browser, "Highlight", Row(2));
        await CaptureElementAsync(panel, "sftp-drop-target-light.png");
        Call(browser, "Highlight", (object?)null);
        Set(files, "SelectedIndex", -1);
        await CaptureElementAsync(panel, "sftp-light.png");
        Check(NoFileCount(), "Clearing selection keeps the footer collapsed");
        Set(panel, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Default"));
        Set(panel, "Height", double.NaN);
        Call(files, "SelectAll");
        await Until(() => Get(total, "Visibility").ToString() == "Visible" && ((string)Get(total,"Text")).Contains("10"),
            "Select all counts folders too");
        var selection = (Array)Call(browser, "Selection")!;
        Check(selection.Length == 10 && selection.Cast<object>().All(item => (string)Get(item, "Name") != ".."),
            "Select all excludes parent navigation");
        Set(Field(browser, "_path"), "Text", "/draft");
        await Until(() => !(bool)Get(parent, "IsEnabled"), "Draft path blocks parent navigation");
        Set(Field(browser, "_path"), "Text", "/device");
        await CheckPermissionsAsync(browser, files, serial);

        // A direct jump makes the previous location different from the parent.
        string CurrentPath() => (string)Get(Field(browser, "_path"), "Text");
        async Task BackTo(string expected)
        {
            Check((bool)Call(parent, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"))!, "Focus parent arrow");
            PostSetupKey(0x5D, 0x5D);
            var presenter = await WaitForMenuAsync(files, "Open the navigation context menu");
            var back = Named(presenter, "SftpBack");
            Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), back)!, "Invoke");
            await Until(() => CurrentPath() == expected && OpenMenu(files) is null, "History returns to " + expected);
        }
        await InvokeAsync(browser, "Navigate", "/device/logs/board-a", false);
        var getName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
        Check(((string)getName.Invoke(null, [parent])!).EndsWith("/device/logs"),
            "Parent arrow announces its destination after a direct jump");
        Press(parent);
        await Until(() => CurrentPath() == "/device/logs", "Parent arrow goes up one level");
        await BackTo("/device/logs/board-a");
        await BackTo("/device");
        device.MoveTo(Path.Combine(root, "sample-device"));
        await InvokeAsync(browser, "Navigate", "/", false);
    }

    private static async Task CheckPermissionsAsync(object browser, object files, object serial)
    {
        Set(files, "SelectedIndex", -1);
        Set(files, "SelectedIndex", 7);
        object ScriptEntry() => ((Array)Get(files, "ItemsSource")).GetValue(7)!;
        Check((string)Get(ScriptEntry(), "Name") == "startup.sh", "Editing the selected script");
        Call(files, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        await Task.Delay(200);
        PostSetupKey(0x5D, 0x5D);
        var presenter = await WaitForMenuAsync(files, "Open the script menu");
        var permission = Named(presenter, "SftpPermissions");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), permission)!, "Invoke");
        await Until(() => (bool)Get(Field(browser, "_tab"), "HasDialog"), "Permission dialog open");
        await Task.Delay(450);
        var dialog = Dialog(serial);
        var input = Named(dialog, "SftpMode");
        bool Enabled() => (bool)Get(dialog, "IsPrimaryButtonEnabled");
        Check((string)Get(input, "Text") == "644" && !Enabled(), "Unchanged mode cannot be submitted");
        Set(input, "Text", "789");
        await Task.Delay(80);
        Check(!Enabled(), "Non-octal digits rejected");
        Check(Get(Named(dialog, "SftpModeError"), "Visibility").ToString() == "Visible",
            "Invalid mode explains how to correct it");
        Press(Named(dialog, "SftpRestoreMode"));
        await Until(() => (string)Get(input, "Text") == "644" && !Enabled(), "Revert to the original mode");
        Set(input, "Text", "744");
        await Until(() => Enabled() && (bool)Get(Named(dialog, "Permission02"), "IsChecked"), "Owner execute follows the mode");
        Set(Named(dialog, "Permission12"), "IsChecked", true);
        Check((string)Get(input, "Text") == "754", "Group execute updates the mode");
        Set(input, "Text", "755");
        await Task.Delay(150);
        Check((string)Get(Named(dialog, "SftpSymbolicMode"), "Text") == "rwxr-xr-x",
            "Symbolic permissions match the proposed mode");
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "sftp-permissions.png");
        Set(dialog, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await Task.Delay(300);
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "sftp-permissions-light.png");
        var previous = ScriptEntry();
        Confirm(dialog);
        await Until(() => !(bool)Get(browser, "Busy") && ScriptEntry() != previous &&
            (string)Get(Get(ScriptEntry(), "Entry"), "Mode") == "755", "Applied mode confirmed in a fresh listing");
    }

    private static async Task CheckTransfersAsync(object browser, object files, object serial)
    {
        string root = Environment.GetEnvironmentVariable("SM_TEST_SSH_ROOT")!;
        string remote = Path.Combine(root, "files");
        var source = Directory.CreateDirectory(Path.Combine(root, "board-data"));
        source.CreateSubdirectory("empty");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "adc.log"), "sample");
        await InvokeAsync(browser, "UploadAsync", (object)new[] { source.FullName });
        Check(Directory.Exists(Path.Combine(remote, "board-data", "empty")), "Folder upload includes empty directory");
        var sort = Field(browser, "_sort").GetType();
        Call(browser, "SetSort", Enum.Parse(sort, "Name"), true);
        string Name(int index) => (string)Get(((Array)Get(files, "ItemsSource")).GetValue(index)!, "Name");
        Check(Name(0) == "logs" && Name(1) == "board-data", "Descending sort with folders first");
        Set(files, "SelectedIndex", 1);
        // Use an isolated DataPackageView. Never change the system clipboard.
        async Task<object> ClipboardView(bool move)
        {
            var package = InvokeAsync(browser, "PrepareClipboardAsync", Call(browser, "Selection"), move);
            await package;
            return Call(Get(package, "Result"), "GetView")!;
        }
        var clipboard = await ClipboardView(false);
        await InvokeAsync(browser, "Navigate", "/logs", false);
        await InvokeAsync(browser, "PasteFromAsync", clipboard);
        var copy = Path.Combine(remote, "logs", "board-data");
        Check(File.Exists(Path.Combine(copy, "adc.log")), "Remote clipboard copies folder into displayed directory");
        var menu = Call(browser, "CreateMenu", (object?)null)!;
        Check(HasAction(menu, "SftpUploadFiles") && HasAction(menu, "SftpUploadFolder") && HasAction(menu, "SftpSort") &&
            HasAction(menu, "SftpPaste") && !HasAction(menu, "SftpDelete"), "Blank area shows folder actions only");
        await Until(() => Call(files, "ContainerFromIndex", 0) is not null, "Folder row laid out");
        var row = Call(files, "ContainerFromIndex", 0)!;
        Check((bool)Call(row, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"))!, "Focus the file list");
        Set(files, "SelectedIndex", -1);
        await Task.Delay(180);
        PostSetupKey(0x5D, 0x5D);
        var presenter = await WaitForMenuAsync(files, "Folder context menu visible");
        await CaptureElementAsync(presenter, "sftp-folder-menu.png");
        var create = Named(presenter, "SftpNewFolder");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), create)!, "Invoke");
        await Task.Delay(450);
        var dialog = Dialog(serial);
        Set(Named(dialog, "RemoteName"), "Text", "archive");
        await Until(() => (bool)Get(Named(dialog, "PrimaryButton"), "IsEnabled"), "Folder name accepted");
        Confirm(dialog);
        await Until(() => !(bool)Get(browser, "Busy") && Directory.Exists(Path.Combine(remote, "logs", "archive")),
            "Create remote folder from the context menu");
        Set(files, "SelectedIndex", 0);
        clipboard = await ClipboardView(true);
        await InvokeAsync(browser, "Navigate", "archive", false);
        await InvokeAsync(browser, "PasteFromAsync", clipboard);
        Check(!Directory.Exists(copy) && File.Exists(Path.Combine(remote, "logs", "archive", "board-data", "adc.log")),
            "Cut moves the folder");
        await InvokeAsync(browser, "Navigate", "/logs", false);
        Set(files, "SelectedIndex", 0);
        var remove = InvokeAsync(browser, "DeleteAsync", Call(browser, "Selection"));
        await Task.Delay(450);
        Check(Directory.Exists(Path.Combine(remote, "logs", "archive")), "No deletion before confirmation");
        Confirm(Dialog(serial));
        await remove;
        Check(!Directory.Exists(Path.Combine(remote, "logs", "archive")), "Confirmed recursive delete");
        await InvokeAsync(browser, "Navigate", "/", false);
        Call(files, "SelectAll");
        var local = Directory.CreateDirectory(Path.Combine(root, "received"));
        await InvokeAsync(browser, "DownloadAsync", Call(browser, "Selection"), local.FullName);
        Check(File.Exists(Path.Combine(local.FullName, "device.json")) &&
            await File.ReadAllTextAsync(Path.Combine(local.FullName, "board-data", "adc.log")) == "sample",
            "Batch download includes file and nested contents");
        Call(browser, "SetSort", Enum.Parse(sort, "Name"), false);
        Set(files, "SelectedIndex", 0);
        remove = InvokeAsync(browser, "DeleteAsync", Call(browser, "Selection"));
        await Task.Delay(450);
        Confirm(Dialog(serial));
        await remove;
        Check(Name(0) == "logs" && Name(1) == "device.json", "Sample directory restored");
    }
}

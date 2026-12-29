using Windows.Foundation;

public static partial class StartupHook
{
    // Only the disposable loopback fixture calls this path. Keep its shell,
    // SFTP navigation, and command draft alive through each layout transition.
    private static async Task CheckSplitSshAsync(object host, object serial, object tab, Func<string> input, string root)
    {
        var session = Field(tab, "_session");
        var terminal = Get(Field(tab, "_terminal"), "View");
        var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        var scale = (double)Get(Get(tab, "XamlRoot"), "RasterizationScale");
        var appWindow = Get(host, "AppWindow");
        void Resize(int width, int height) =>
            Call(appWindow, "Resize", new Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
        void Split(object source, object destination, string side) =>
            Call(host, "MoveTab", source, destination, Enum.Parse(drop, side), -1);
        var workspace = Field(host, "_workspace");
        void Merge()
        {
            // Match the layout menu: the group invoking Merge supplies the selected tab.
            Call(workspace, "Select", tab);
            Call(workspace, "Merge");
            Call(host, "RefreshWorkspace");
            Call(host, "FocusActiveTab");
        }
        void UndoMerge()
        {
            Call(workspace, "Undo");
            Call(host, "RefreshWorkspace");
            Call(host, "FocusActiveTab");
        }
        double Width(object e) => (double)Get(e, "ActualWidth");
        double Height(object e) => (double)Get(e, "ActualHeight");
        Point Origin(object e) => (Point)Call(Call(e, "TransformToVisual", tab)!, "TransformPoint", new Point())!;
        bool Inside(object e) => Width(e) > 0 && Height(e) > 0 && Origin(e).X >= -1 && Origin(e).Y >= -1 &&
            Origin(e).X + Width(e) <= Width(tab) + 1 && Origin(e).Y + Height(e) <= Height(tab) + 1;
        void CheckLayout(object panel, bool narrow)
        {
            Check(Inside(terminal) && Width(terminal) > 150 && Height(terminal) > 40, "Usable terminal");
            Check(Inside(panel) && (narrow
                ? Origin(panel).Y >= Origin(terminal).Y + Height(terminal) - 1
                : Origin(panel).X >= Origin(terminal).X + Width(terminal) - 1), "Panel fits beside or below terminal");
            foreach (var button in new[] { "_find", "_connect", "_commands", "_files", "_agent", "_log", "_disconnect" })
                Check(Inside(Field(tab, button)), button + " inside SSH group");
            Check(Field(tab, "_session") == session && Get(Field(tab, "_terminal"), "View") == terminal,
                "Retained shell and terminal");
        }

        Resize(1200, 800);
        var pointer = Environment.GetEnvironmentVariable("SM_TEST_SFTP_POINTER") == "1";
        var app = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        if (pointer)
            Check(app != 0 && SetWindowPos(app, -1, 4, 4, 0, 0, 1), "Keep the disposable drag fixture in view");
        await ConnectMock(Field(serial, "_viewModel"));
        // Leave the caption buttons in the serial pane so the SSH pane can reach 300 DIP.
        Split(tab, serial, "Left");
        var peer = Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!;
        await Until(() => (bool)Field(peer, "_isXtermReady"), "Peer loaded");
        Split(peer, tab, "Left");
        Call(host, "Select", tab);
        await Until(() => Width(tab) is > 260 and < 310, "Narrow SSH group");
        var address = Field(tab, "_address");
        var original = (string)Get(address, "Text");
        Set(address, "Text", "embedded@linux-board-with-a-long-hostname.example.invalid:2222");
        await Until(() => (bool)Get(address, "IsTextTrimmed"), "Long SSH login has an ellipsis in a narrow group");
        Set(address, "Text", original);
        await Until(() => !(bool)Get(address, "IsTextTrimmed"), "Short login fits after changing the address");
        Press(Field(tab, "_files"));
        await Until(() => Field(tab, "_browser") is { } b && Field(b, "_folder") is not null, "Narrow SFTP list loaded");
        var browser = Field(tab, "_browser");
        var files = Get(browser, "Panel");
        var grip = Get(browser, "ResizeHandle");
        async Task CheckResizeAsync(bool below)
        {
            double Size(object element) => below ? Height(element) : Width(element);
            var initial = Size(files);
            var console = Size(terminal);
            Check(Inside(grip) && Size(grip) >= 6 && (below
                ? Origin(grip).Y + Height(grip) <= Origin(files).Y + 1
                : Origin(grip).X + Width(grip) <= Origin(files).X + 1), "File resize target fits the gap");
            FocusGroupControl(grip);
            if (below) PostSetupKey(0x26, 0x48); // Up
            else PostSetupKey(0x25, 0x4b); // Left
            await Until(() => Size(files) > initial && Size(terminal) < console, "Arrow key grows file panel");
            if (pointer)
            {
                await Task.Delay(200); // Let the new handle position reach the screen.
                var before = Size(files);
                await DragGroupAsync(app, grip, terminal, below ? .5 : .78, below ? .65 : .5);
                Check(Size(files) > before + 50, "Dragging across the terminal grows the file panel");
            }
            Check(Math.Abs(Size(files) + Size(terminal) - initial - console) < 2, "Resize shares space with the console");
            CheckLayout(files, below);
        }
        CheckLayout(files, true);
        Check(Inside(Named(files, "SftpHide")) && Inside(Field(browser, "_refresh")), "SFTP actions accessible");
        await CheckResizeAsync(true);
        var preferredHeight = Height(files);
        await CaptureElementAsync(tab, "ssh-split-files.png");

        Directory.CreateDirectory(Path.Combine(root, "files", "nav-cancel"));
        var pending = InvokeAsync(browser, "Navigate", "/nav-cancel", false);
        await Until(() => File.Exists(Path.Combine(root, "nav-started")), "Server holds real directory read");
        Merge();
        await Task.Delay(350);
        CheckLayout(files, false);
        Check(Math.Abs(Width(files) - 368) < 1, "Original wide file panel");
        await CheckResizeAsync(false);
        var preferredWidth = Width(files);
        File.WriteAllText(Path.Combine(root, "nav-resume"), "");
        await pending;
        Check((string)Get(Field(browser, "_path"), "Text") == "/nav-cancel", "SFTP read survived merging groups");
        // Exercise the panel's real PreviewKeyDown route without starting a
        // Windows Explorer drag or sending Escape outside this test process.
        var drag = browser.GetType().GetField("_drag", Members)!;
        using (var cancellation = new CancellationTokenSource())
        {
            Check(drag.GetValue(browser) is null, "No system drag active");
            drag.SetValue(browser, cancellation);
            try
            {
                FocusGroupControl(Field(browser, "_path"));
                PostSetupKey(0x1b, 1);
                await Until(() => cancellation.IsCancellationRequested, "Escape reaches SFTP drag cancellation");
                Check(Field(host, "_active") == tab && (bool)Get(workspace, "CanUndo"),
                    "SFTP cancellation keeps the active tab and layout history");
            }
            finally { drag.SetValue(browser, null); }
        }
        if (pointer)
        {
            FocusGroupControl(grip);
            await DragGroupAsync(app, grip, terminal, .8, .5, whileHeld: async () =>
            {
                Check(Width(files) > preferredWidth + 20, "File resize in progress before switching axes");
                preferredWidth = Width(files);
                UndoMerge();
                await Until(() => Width(tab) < 310 && Width(grip) > Height(grip),
                    "Files moved below the terminal while the mouse was held");
                await Until(() => Get(grip, "PointerCaptures") is not System.Collections.IEnumerable captures ||
                    !captures.Cast<object>().Any(), "Changing axes cancels the drag before mouse up");
            });
        }
        else UndoMerge();
        await Task.Delay(350);
        CheckLayout(files, true);
        Check(Math.Abs(Height(files) - preferredHeight) < 1, "Independent file height restored after split");
        Resize(1200, 430);
        await Until(() => Height(files) < preferredHeight, "Short window constrains the file list");
        CheckLayout(files, true);
        Resize(1200, 800);
        await Until(() => Math.Abs(Height(files) - preferredHeight) < 1, "Growing the window restores the chosen height");
        Press(Field(browser, "_parent"));
        await Until(() => (string)Get(Field(browser, "_path"), "Text") == "/" && !(bool)Get(browser, "Busy"),
            "Parent navigation after restore");
        Press(Named(files, "SftpHide"));
        await Until(() => Height(terminal) > Height(tab) * .7, "Terminal reclaims hidden panel space");
        Check(Get(grip, "Visibility").ToString() == "Collapsed", "Hiding files hides the handle");

        Merge();
        Press(Field(tab, "_files"));
        await Until(() => Math.Abs(Width(files) - preferredWidth) < 1, "Reopening restores the chosen file width");
        if (pointer)
        {
            await Task.Delay(250);
            await ClickPanelAsync(grip);
        }
        else Call(Get(browser, "Resizer"), "ResetSize");
        await Until(() => Math.Abs(Width(files) - 368) < 1, "File width restored to default");
        await CheckFileShortcutsAsync(tab, browser, serial, root);
        Press(Field(tab, "_commands"));
        await Until(() => Field(tab, "_commandPanel") is { } p &&
            Call(Field(p, "Commands"), "ContainerFromIndex", 0) is not null, "Command list loaded");
        var commands = Field(tab, "_commandPanel");
        Check(Get(grip, "Visibility").ToString() == "Collapsed", "Quick commands replace the file handle");
        var list = Field(commands, "Commands");
        object RowButton(string name) => Named(Call(list, "ContainerFromIndex", 0)!, name);
        CheckLayout(commands, false);
        Check(Math.Abs(Width(commands) - 334) < 1, "Original wide command panel");
        var commandGrip = Get(commands, "ResizeHandle");
        FocusGroupControl(commandGrip);
        PostSetupKey(0x25, 0x4b);
        await Until(() => Width(commands) > 334 && Width(terminal) > 200, "Command panel grows independently");
        if (pointer)
        {
            await Task.Delay(200);
            await DragGroupAsync(app, commandGrip, terminal, .80, .5);
            Check(Width(commands) > 410, "Command handle grows side panel");
            await ClickPanelAsync(commandGrip);
        }
        else Call(Get(commands, "Resizer"), "ResetSize");
        await Until(() => Math.Abs(Width(commands) - 334) < 1, "Command width restored to default");
        await CaptureElementAsync(commands, "ssh-commands-wide.png");
        Press(RowButton("EditCommand"));
        var editor = Field(commands, "CommandText");
        Set(editor, "Text", "draft stays local");
        UndoMerge();
        await Task.Delay(400);
        CheckLayout(commands, true);
        var initialHeight = Height(commands);
        FocusGroupControl(commandGrip);
        PostSetupKey(0x26, 0x48);
        await Until(() => Height(commands) > initialHeight && Height(terminal) > 40, "Stacked command panel resizes");
        if (pointer)
        {
            await Task.Delay(200);
            await DragGroupAsync(app, commandGrip, terminal, .5, .73);
            Check(Height(commands) > initialHeight + 30, "Command handle grows bottom panel");
            await ClickPanelAsync(commandGrip);
        }
        else Call(Get(commands, "Resizer"), "ResetSize");
        await Until(() => Math.Abs(Height(commands) - initialHeight) < 1, "Command height restored to default");
        Check((string)Get(editor, "Text") == "draft stays local" &&
            Inside(Field(commands, "SaveCommand")) && Inside(Field(commands, "CancelEdit")), "Editor retained and usable");
        var resizer = Get(commands, "Resizer");
        Call(resizer, "Resize", 120d);
        await Until(() => Height(commands) <= 120, "Command editor at minimum panel height");
        bool InPanel(object item) => Inside(item) && Origin(item).Y >= Origin(commands).Y &&
            Origin(item).Y + Height(item) <= Origin(commands).Y + Height(commands) + 1;
        Check(InPanel(Field(commands, "SaveCommand")) && InPanel(Field(commands, "CancelEdit")) &&
            InPanel(Field(commands, "DeleteCommand")), "Short panel keeps command actions visible");
        Set(editor, "Text", new string('a', 250));
        await Until(() => Height(editor) > 40, "Long draft wraps in the short panel");
        Check(InPanel(Field(commands, "SaveCommand")) && InPanel(Field(commands, "CancelEdit")),
            "Wrapping a draft does not push actions below the panel");
        Call(resizer, "ResetSize");
        Press(Field(commands, "CancelEdit"));
        await Until(() => Call(list, "ContainerFromIndex", 0) is not null, "List restored");
        await CaptureElementAsync(tab, "ssh-commands.png");
        Check(Inside(RowButton("CopyCommand")) && Inside(RowButton("EditCommand")) && Inside(RowButton("RunCommand")) &&
            Inside(Field(commands, "AddCommand")) && Inside(Field(commands, "HideCommands")), "Visible command controls");
        Resize(1200, 430);
        await Task.Delay(350);
        CheckLayout(commands, true);
        Check(Inside(RowButton("RunCommand")), "Run command fits a short narrow group");
        Check(input() == "", "Resizing and editing did not send commands");
        Press(RowButton("RunCommand"));
        await Until(() => input() == "uptime\r", "One command reached the same loopback shell");
        Press(Field(commands, "HideCommands"));
        Check((bool)Get(Field(serial, "_viewModel"), "IsConnected"), "Serial peer retained");
        // Observe the same click, before asynchronous transport cleanup can
        // remove the browser. The toolbar can still look enabled at this point.
        var disconnect = Field(tab, "_disconnect");
        var click = disconnect.GetType().GetEvent("Click")!;
        bool? couldReveal = null;
        bool startedRead = false;
        Action<object, object> observe = (_, _) =>
        {
            couldReveal = (bool)Get(browser, "CanReveal");
            Call(browser, "Navigate", "/logs", false);
            startedRead = (bool)Get(browser, "Busy");
        };
        var handler = observe.Method.CreateDelegate(click.EventHandlerType!, observe.Target);
        click.AddEventHandler(disconnect, handler);
        try
        {
            Press(disconnect);
            await Until(() => couldReveal.HasValue, "Disconnect click reached the SSH tab");
            Check(couldReveal == false && !startedRead, "Disconnect immediately blocks reveal and directory reads");
        }
        finally { click.RemoveEventHandler(disconnect, handler); }
        await Until(() => Field(tab, "_connection") is null, "Disconnected from narrow group");
        await InvokeAsync(Field(serial, "_viewModel"), "DisconnectAsync", CancellationToken.None);
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Clean split shutdown");
    }
}

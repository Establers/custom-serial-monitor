using System.Collections;

public static partial class StartupHook
{
    // The Python loopback server only echoes PTY input. Verify the actual bytes
    // received from the app, including the number of line terminators.
    private static async Task CheckSshCommandsAsync(object host, object serial, bool current)
    {
        static string Setting(string key) => Environment.GetEnvironmentVariable("SM_TEST_SSH_" + key)!;
        var received = Path.Combine(Setting("ROOT"), "received.bin");
        string Input()
        {
            // Share the file with the echo server even when the next click
            // arrives while we are reading the previous bytes on Windows.
            if (!File.Exists(received)) return "";
            using var stream = File.Open(received, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        await Until(() => (bool)Get(Field(serial, "_viewModel"), "TabReady"), "Shared terminal settings loaded");
        var store = Field(host, "_sshProfiles");
        var library = store.GetType().Assembly;
        var profile = Activator.CreateInstance(library.GetType("SerialMonitor.Ssh.SshProfile")!,
            "Board", "127.0.0.1", int.Parse(Setting("PORT")), "test", null)!;
        foreach (var (name, text) in new[] { ("Device status", "uptime"), ("Disk usage", "df -h"),
            ("Memory", "free -h"), ("System check", "hostname && whoami && df -h"), ("Service status", "systemctl status myapp") })
        {
            var command = Activator.CreateInstance(library.GetType("SerialMonitor.Ssh.SshCommand")!, name, text)!;
            await InvokeAsync(store, "SaveCommandAsync", profile, command, CancellationToken.None);
        }

        // A bound, non-listening loopback socket fails before authentication.
        // Correct the address in the same tab and complete the real login below.
        var retry = current && Environment.GetEnvironmentVariable("SERIAL_TABS_SSH_COMMANDS") == "After"
            && string.IsNullOrEmpty(Setting("EDITOR_SAMPLE"));
        using var unused = retry ? new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp) : null;
        object initial = profile;
        if (unused is not null)
        {
            unused.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            initial = Activator.CreateInstance(profile.GetType(), "Board", "127.0.0.1",
                ((System.Net.IPEndPoint)unused.LocalEndPoint!).Port, "test", null)!;
        }
        Call(host, "OpenSsh", initial, null);
        var tab = Field(host, "_active");
        Set(tab, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        var toggle = Field(tab, "_commands");
        await Until(() => (bool)Get(toggle, "IsLoaded") && (double)Get(toggle, "ActualWidth") > 0,
            "SSH command toolbar arranged");
        Check(!(bool)Get(toggle, "IsEnabled"), "Unavailable before connecting");
        // The first WebView2 startup has its own 20-second bound. Do not charge
        // that cold start against the time allowed to present the host key.
        await InvokeAsync(tab, "InitializeTerminalAsync");
        Check(!(bool)Get(toggle, "IsEnabled"), "Terminal ready but unauthenticated");
        bool Visible(object element) => Get(element, "Visibility").ToString() == "Visible";
        bool WhileConnecting(bool ready) => Field(tab, "_connection") is not null
            ? ready : throw new InvalidOperationException("Loopback SSH stopped: " + Get(tab, "Status"));
        if (current)
        {
            if (retry)
            {
                var login = Activator.CreateInstance(tab.GetType().Assembly.GetType("SerialMonitor.WinUI.SshLogin")!,
                    "sample", false, false)!;
                Call(tab, "Connect", login);
                await Until(() => Field(tab, "_connection") is null && Field(tab, "_failure") is not null,
                    "Failed first connection completed before correcting the endpoint");
                Check(Field(tab, "_session") is null && !(bool)Get(tab, "HasDialog"), "No stale session or dialog");
                var diagnostics = tab.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.RuntimeDiagnostics")!;
                var trace = Path.Combine((string)diagnostics.GetProperty("DirectoryPath")!.GetValue(null)!, "last_ssh.txt");
                await Until(() => File.Exists(trace) && File.ReadAllText(trace).Contains("ConnectFailed"),
                    "A failed connection leaves a persistent SSH diagnostic");
                Check(!File.ReadAllText(trace).Contains("127.0.0.1"), "SSH diagnostics omit the connection address");
                await CheckCancelledHostPromptAsync(host, serial, tab);
            }
            var connecting = InvokeAsync(tab, "ShowConnectionAsync");
            await Task.Delay(450);
            var setup = Dialog(serial);
            if (retry) Set(Named(setup, "SshPort"), "Text", Setting("PORT"));
            var password = Named(setup, "SshSecret");
            Set(password, "Password", Setting("PASSWORD"));
            var flyout = Get(password, "ContextFlyout");
            Call(flyout, "ShowAt", password);
            var passwordMenu = await WaitForMenuAsync(password, "Password context menu opened");
            CheckMenuRows(passwordMenu, "Password");
            Check(HasAction(passwordMenu, "paste") && !HasAction(passwordMenu, "copy") && !HasAction(passwordMenu, "cut"),
                "Password cannot be copied or cut");
            Call(flyout, "Hide");
            await Until(() => OpenMenu(password) is null, "Password menu closed");
            Set(Named(setup, "SshRememberPassword"), "IsChecked", true);
            await Until(() => (bool)Get(setup, "IsPrimaryButtonEnabled"), "Password login ready");
            var view = Get(Field(tab, "_terminal"), "View");
            var visibility = Xaml("UIElement").GetProperty("VisibilityProperty")!.GetValue(null);
            var register = view.GetType().GetMethod("RegisterPropertyChangedCallback")!;
            var collapsed = false;
            Action<object, object> observe = (_, _) => collapsed |= !Visible(view);
            var cookie = register.Invoke(view, [visibility, observe.Method.CreateDelegate(
                register.GetParameters()[1].ParameterType, observe.Target)]);
            try
            {
                Confirm(setup);
                await connecting;
                Check(!collapsed && Visible(view), "Correcting a failed first login keeps the empty WebView visible");
            }
            finally { Call(view, "UnregisterPropertyChangedCallback", visibility, cookie); }
        }
        else Call(tab, "Connect", Setting("PASSWORD"));
        await Until(() => WhileConnecting((bool)Get(tab, "HasDialog")), "SSH host key prompt");
        if (current) Check(Visible(Field(tab, "_status")), "Connecting status visible");
        await Task.Delay(500);
        var prompt = Dialog(serial);
        Check(((string)Get(Get(prompt, "Content"), "Text")).Contains(Setting("PIN")), "Loopback fingerprint matches");
        Confirm(prompt);
        await Until(() => WhileConnecting((bool)Get(toggle, "IsEnabled")), "Authenticated shell ready");
        if (current) await Until(() => (bool)Call(store, "HasPassword", profile)!, "Verified password saved");
        if (current && Environment.GetEnvironmentVariable("SM_TEST_EDITOR_SAMPLE") is { Length: > 0 } sample)
        {
            await BenchmarkEditorAsync(host, tab, Setting("ROOT"), sample);
            return;
        }
        if (Environment.GetEnvironmentVariable("SERIAL_TABS_SSH_COMMANDS") == "Split")
        {
            await CheckSplitSshAsync(host, serial, tab, Input, Setting("ROOT"));
            return;
        }
        if (current && Environment.GetEnvironmentVariable("SERIAL_TABS_EXPLORER") is { Length: > 0 } explorer)
        {
            await CheckExplorerAsync(tab, Setting("ROOT"), explorer);
            return;
        }
        var console = Field(tab, "_terminal");
        var terminalView = Get(console, "View");
        var originalWidth = (double)Get(terminalView, "ActualWidth");
        var originalHeight = (double)Get(terminalView, "ActualHeight");
        Press(toggle);
        if (!current)
        {
            await Until(() => (bool)Get(tab, "HasDialog"), "Legacy command dialog opened");
            await Task.Delay(500);
            var dialog = Dialog(serial);
            Set(Named(dialog, "SshCommandList"), "SelectedIndex", 0);
            await CaptureElementAsync(Named(dialog, "BackgroundElement"), "ssh-commands.png");
            Call(dialog, "Hide");
            return;
        }

        var status = Field(tab, "_status");
        var buttonSize = (double)Get(Field(tab, "_connect"), "FontSize");
        Check((double)Get(Field(tab, "_address"), "FontSize") == buttonSize && (double)Get(status, "FontSize") == buttonSize,
            "SSH address and status match the reconnect button text size");
        Check(!Visible(status) && !string.IsNullOrWhiteSpace((string)Get(tab, "Status")),
            "Connected status retained for the tab without duplicating it in the toolbar");

        await Until(() => Field(tab, "_commandPanel") is not null, "Quick commands opened");
        var panel = Field(tab, "_commandPanel");
        object Control(string name) => panel.GetType().GetField(name, Members)?.GetValue(panel) ?? Named(panel, name);
        void CheckIcon(object button, string glyph)
        {
            var getName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
            Check(Visible(button) && Get(button, "Content") is { } icon && icon.GetType().Name == "FontIcon" &&
                (string)Get(icon, "Glyph") == glyph && getName.Invoke(null, [button]) is string { Length: > 0 },
                $"{Get(button, "Name")} is a labelled icon button");
        }
        // Visibility can change before WinUI attaches the editor's template.
        // Wait for a real layout pass before interacting with those buttons.
        bool EditorReady() => Visible(Control("Editor")) && Tree(panel).Any(node =>
            node.GetType().Name == "Button" && (string)Get(node, "Name") == "SaveCommand" &&
            (double)Get(node, "ActualWidth") > 0);
        object? RowButton(string name, string text)
        {
            var list = Control("Commands");
            if (Call(list, "ContainerFromIndex", 0) is not { } row) return null;
            return Tree(row).FirstOrDefault(node =>
                node.GetType().Name == "Button" && (string)Get(node, "Name") == name &&
                Get(node, "DataContext") is { } command && command.GetType().Name == "SshCommand" &&
                (string)Get(command, "Text") == text && (bool)Get(node, "IsLoaded") &&
                (double)Get(node, "ActualWidth") > 0);
        }
        bool Enabled(string name) => (bool)Get(Control(name), "IsEnabled");
        void TypeText(string name, string value) => Set(Control(name), "Text", value);
        string[] Lines() => (Get(Control("Commands"), "ItemsSource") as IEnumerable)?.Cast<object>()
            .Select(command => (string)Get(command, "Text")).ToArray() ?? [];
        await Until(() => Lines().Length == 5 && !(bool)Get(tab, "HasDialog"), "Five commands, no modal dialog");
        var tools = new[] { "_find", "_connect", "_commands", "_files", "_agent", "_log", "_disconnect" };
        object Tool(string field) => Field(tab, field);
        object Stroke(string field) => Get(Get(Tree(Tool(field)).First(node => node.GetType().Name == "Path"), "Stroke"), "Color");
        bool SelectedTool(string field) => !Equals(Get(Tool(field), "Style"), Get(Tool("_find"), "Style"));
        var nameOf = Xaml("Automation.AutomationProperties").GetMethod("GetName")!;
        var tipOf = tab.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.AppToolTipService")!
            .GetMethod("GetToolTip")!;
        foreach (var field in tools)
        {
            var button = Tool(field);
            var label = nameOf.Invoke(null, [button]) as string;
            Check(!string.IsNullOrWhiteSpace(label) && tipOf.Invoke(null, [button]) is string tip && tip.Contains(label) &&
                Tree(button).Any(node => node.GetType().Name == "Path" && (double)Get(node, "ActualWidth") > 0),
                field + " has a visible outline, tooltip and accessible name");
        }
        Check(tools.Sum(field => (double)Get(Tool(field), "ActualWidth")) < 300 &&
            SelectedTool("_commands") && !SelectedTool("_files"), "Compact toolbar marks the open commands");
        var darkSearch = Stroke("_find");
        Check(!Equals(darkSearch, Stroke("_commands")), "Selected command icon has an accent stroke");
        CheckIcon(Control("AddCommand"), "\uE710");
        var surface = Control("Surface");
        var lockedPath = (string)Call(store, "CommandPath", profile, "Disk usage")!;
        using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await InvokeAsync(panel, "RefreshAsync", null, null);
            TypeText("Search", "uptime");
            Check(Lines().Length == 0 && Visible(Control("Notice")) && !Enabled("CommandActions"),
                "A failed refresh cannot expose stale commands even after filtering");
            PostSetupKey(13, 0x1c);
            await Task.Delay(100);
            Check(Visible(panel) && Input() == "", "Enter on a failed refresh sends nothing");
        }
        TypeText("Search", "");
        await InvokeAsync(panel, "RefreshAsync", null, null);
        await Until(() => Lines().Length == 5 && !Visible(Control("Notice")), "Retry restores the command list");
        await CaptureElementAsync(surface, "ssh-commands.png");
        var position = (Windows.Foundation.Point)Call(Call(panel, "TransformToVisual", terminalView)!,
            "TransformPoint", new Windows.Foundation.Point())!;
        Check(position.X >= (double)Get(terminalView, "ActualWidth") && (double)Get(terminalView, "ActualWidth") < originalWidth &&
            (double)Get(terminalView, "ActualHeight") == originalHeight, "Quick commands dock to the right without covering output");
        Check(!Visible(Control("Summary")) && ((string)Get(Control("Search"), "PlaceholderText")).Contains("5") &&
            Call(panel, "FindName", "Footer") is null, "Count in search, no permanent footer");
        bool Searching() => Visible(Control("SearchRow"));
        bool SearchFocused() => Get(Control("Search"), "FocusState").ToString() != "Unfocused";
        Check(Searching() && SearchFocused(), "Command panel opens with search focused");
        PressQuickFind();
        await Until(() => Searching() && SearchFocused(), "Ctrl+F immediately focuses command search");
        TypeText("Search", "uptime");
        await Until(() => Lines().Length == 1, "Filter by a command");
        await CaptureElementAsync(surface, "ssh-commands-search.png");
        var search = Control("Search");
        bool Selected(int start, int length) => SearchFocused() && (string)Get(search, "Text") == "uptime" &&
            (int)Get(search, "SelectionStart") == start && (int)Get(search, "SelectionLength") == length;
        Call(search, "Select", 6, 0);
        PressQuickFind();
        await Until(() => Selected(0, 6), "Repeated Ctrl+F selects the entire query");
        Call(search, "Select", 2, 3);
        PostSetupKey(0x5D, 0x5D);
        var searchMenu = await WaitForMenuAsync(search, "Search text context menu opened");
        CheckMenuRows(searchMenu, "Search text");
        Check((bool)Get(ActionNamed(searchMenu, "copy")!, "IsEnabled") && HasAction(searchMenu, "cut") &&
            HasAction(searchMenu, "paste"), "Text input offers native clipboard operations");
        await CaptureElementAsync(searchMenu, "text-menu.png");
        InvokeMenuAction(searchMenu, "selectAll");
        await Until(() => OpenMenu(search) is null && Selected(0, 6), "Select all acts on the focused search box");
        Call(search, "Select", 1, 2);
        Call(tab, "SettingsChanged");
        await Task.Yield();
        Check(Selected(1, 2), "SSH settings keep the quick command search focus and selection");
        Set(tab, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await Until(() => Get(search, "ActualTheme").ToString() == "Light", "Command search switches to light theme");
        await CaptureElementAsync(surface, "ssh-commands-search-light.png");
        Check(!Equals(Stroke("_find"), darkSearch) && !Equals(Stroke("_find"), Stroke("_commands")),
            "Toolbar strokes follow the theme and preserve the selection");
        Check(Selected(1, 2), "Theme change keeps the quick command search focus and selection");
        Set(tab, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        Call(host, "Select", serial);
        await Until(() => !Visible(tab), "SSH tab hidden while searching");
        Call(host, "SelectFromHeader", tab);
        await Until(() => Visible(tab) && Selected(1, 2), "Tab header keeps the restored command search and selection");
        PressQuickFind();
        await Until(() => Selected(0, 6), "Repeated Ctrl+F selects the query without inserting F");
        await CaptureElementAsync(surface, "ssh-commands-search-selected.png");
        Check(Selected(0, 6), "Command search selection survives layout");
        bool ConsoleFocused() => Get(terminalView, "FocusState").ToString() != "Unfocused";
        FocusGroupControl(Control("CommandActions"));
        Call(host, "Select", serial);
        await Until(() => !Visible(tab), "Hide SSH with the command menu button focused");
        Call(host, "Select", tab);
        await Until(() => Visible(tab) && SearchFocused() && !ConsoleFocused(),
            "Returning from a non-input panel control keeps keystrokes out of the shell");
        Call(console, "FocusConsole");
        await Until(() => ConsoleFocused() && Visible(panel), "Console stays usable beside the command panel");
        Call(host, "Select", serial);
        await Until(() => !Visible(tab), "Switch away from the console");
        Call(host, "Select", tab);
        await Until(() => Visible(tab) && ConsoleFocused() && !SearchFocused(),
            "A docked panel does not steal the console's focus after switching tabs");
        FocusGroupControl(search);
        PostSetupKey(27, 1);
        await Until(() => !Visible(panel) && ConsoleFocused() && (double)Get(terminalView, "ActualWidth") == originalWidth,
            "Escape hides the dock and restores the full console");
        Check(Input() == "", "Search and tab switches send nothing");
        var terminalWeb = Get(terminalView, "CoreWebView2");
        await (Windows.Foundation.IAsyncOperation<string>)Call(terminalWeb, "ExecuteScriptAsync",
            "document.dispatchEvent(new KeyboardEvent('keydown',{key:'Q',code:'KeyQ',shiftKey:true,ctrlKey:true,bubbles:true}))")!;
        await Task.Delay(160);
        Check(!Visible(panel), "Ctrl+Shift+Q does not open quick commands");
        await (Windows.Foundation.IAsyncOperation<string>)Call(terminalWeb, "ExecuteScriptAsync",
            "document.dispatchEvent(new KeyboardEvent('keydown',{key:'P',code:'KeyP',shiftKey:true,ctrlKey:true,bubbles:true}))")!;
        await Until(() => Visible(panel) && SearchFocused() && Lines().Length == 5 &&
            RowButton("FavoriteCommand", "uptime") is not null, "Ctrl+Shift+P opens the SSH command panel");
        var list = Control("Commands");
        int Selection() => (int)Get(list, "SelectedIndex");
        Check(Selection() == 0, "First result selected");
        PostSetupKey(0x28, 0x50);
        await Until(() => Selection() == 1 && SearchFocused(), "Down selects the second result without moving input focus");
        PostSetupKey(0x26, 0x48);
        await Until(() => Selection() == 0, "Up returns to the first result");
        TypeText("Search", "free -h");
        await Until(() => RowButton("FavoriteCommand", "free -h") is not null, "Favorite target filtered");
        Press(RowButton("FavoriteCommand", "free -h")!);
        await Until(() => !(bool)Field(panel, "_busy") && Get(list, "SelectedItem") is { } item && (bool)Get(item, "Favorite"),
            "Star is saved, remains selected and keeps the filter");
        TypeText("Search", "");
        await Until(() => Lines().Length == 5 && Lines()[0] == "free -h", "Favorite precedes ordinary results");
        await CaptureElementAsync(surface, "ssh-commands-favorite.png");
        CheckIcon(RowButton("FavoriteCommand", "free -h")!, "\uE735");
        Press(Control("HideCommands"));
        await Until(() => !Visible(panel), "Dismiss from close button");
        Press(toggle);
        await Until(() => Visible(panel) && !(bool)Field(panel, "_busy") && Lines()[0] == "free -h" &&
            RowButton("FavoriteCommand", "free -h") is not null, "Favorite survives reopening");
        Press(RowButton("FavoriteCommand", "free -h")!);
        await Until(() => !(bool)Field(panel, "_busy") && Lines()[0] == "uptime", "Removing a favorite restores name order");
        Check(Get(list, "SelectedItem") is { } unstarred && (string)Get(unstarred, "Text") == "free -h" &&
            !(bool)Get(unstarred, "Favorite"), "Reordering preserves the selected command, not the row number");
        await Until(() => RowButton("FavoriteCommand", "uptime") is not null, "Unstarred row ready");
        CheckIcon(RowButton("FavoriteCommand", "uptime")!, "\uE734");
        TypeText("Search", "uptime");
        await Until(() => Lines().Length == 1 && RowButton("RunCommand", "uptime") is not null, "Filtered row is current");
        async Task EditSelectedAsync()
        {
            Press(Control("CommandActions"));
            var menu = await WaitForMenuAsync(panel, "Selected command menu");
            Check(HasAction(menu, "CopyCommand") && HasAction(menu, "EditCommand") && HasAction(menu, "DeleteCommand"),
                "The menu offers copy, edit and delete");
            InvokeMenuAction(menu, "EditCommand");
            await Until(EditorReady, "Separate editor");
        }
        string? copied = null;
        Func<string, CancellationToken, Task> copy = (text, _) => { copied = text; return Task.CompletedTask; };
        await InvokeAsync(panel, "CopyCommandAsync", Get(list, "SelectedItem"), copy);
        Check(copied == "uptime" && Input() == "", "Copy command does not append Enter or send SSH input");
        await CaptureElementAsync(surface, "ssh-command-copied.png");
        CheckIcon(RowButton("RunCommand", "uptime")!, "\uE768");
        await EditSelectedAsync();
        CheckIcon(Control("DeleteCommand"), "\uE74D");
        Check(Get(Control("DeleteCommand"), "Parent") == Get(Control("SaveCommand"), "Parent") &&
            Call(panel, "FindName", "RunOnce") is null, "Delete shares the save row and the editor cannot run commands");
        Check(!Enabled("SaveCommand") && (string)Get(Control("CommandText"), "Text") == "uptime", "Original command in editor");
        TypeText("CommandText", "uptime -p");
        await Until(() => Enabled("SaveCommand"), "Edit can be saved");
        await CaptureElementAsync(surface, "ssh-commands-edit.png");
        var beforeDraft = Get(list, "SelectedItem");
        // Reproduce the disabled editor during a pending write, without a timing race.
        Set(Control("Editor"), "IsEnabled", false);
        Call(console, "FocusConsole");
        await Until(ConsoleFocused, "Console active while command fields are disabled");
        await InvokeAsync(tab, "OpenCommandsAsync");
        Check(Get(Control("HideCommands"), "FocusState").ToString() != "Unfocused" && !ConsoleFocused(),
            "The command shortcut cannot leave input in the console while saving");
        Set(Control("Editor"), "IsEnabled", true);
        FocusGroupControl(Control("CommandText"));
        PostSetupKey(27, 1);
        await Until(() => !Visible(panel) && ConsoleFocused(), "Escape hides an unfinished editor");
        var changedElsewhere = Activator.CreateInstance(library.GetType("SerialMonitor.Ssh.SshCommand")!,
            "Device status", "uptime -s")!;
        await InvokeAsync(store, "SaveCommandAsync", profile, changedElsewhere, CancellationToken.None);
        Press(toggle);
        await Until(() => Visible(panel) && EditorReady() && (string)Get(Control("CommandText"), "Text") == "uptime -p",
            "Reopening restores the unfinished draft");
        CheckConnectionRows(panel, panel, "CommandName", "CommandText");
        var lineHeight = (double)Get(Control("CommandText"), "ActualHeight");
        TypeText("CommandText", "journalctl -u myapp.service --since yesterday --no-pager --output short-iso --lines=100 --priority=warning");
        await Until(() => (double)Get(Control("CommandText"), "ActualHeight") > lineHeight, "Long commands wrap in the editor");
        Press(Control("CancelEdit"));
        await Until(() => Visible(Control("Browse")) && !(bool)Field(panel, "_busy"), "Cancel returns to the list");
        Check(Lines().SequenceEqual(["uptime -s"]) && Input() == "",
            "Discarding a reopened draft reveals the other tab's change without sending stale text");
        await InvokeAsync(store, "SaveCommandAsync", profile, beforeDraft, CancellationToken.None);
        await InvokeAsync(panel, "RefreshAsync", null, null);
        Check(Lines().SequenceEqual(["uptime"]), "Original command restored in the disposable fixture");
        Check(Searching() && SearchFocused(), "Cancelling an edit returns to search");
        PressQuickFind();
        await Until(() => Searching() && SearchFocused(), "Ctrl+F works again after editing");
        TypeText("Search", "no matches");
        await Until(() => Lines().Length == 0 && Visible(Control("Empty")), "No-match hint");
        PostSetupKey(13, 0x1c);
        await Task.Delay(120);
        Check(Visible(panel) && Input() == "", "Enter with no match is a no-op");
        TypeText("Search", " STATUS ");
        await Until(() => Lines().Length == 2, "Case-insensitive name search");
        PostSetupKey(0x28, 0x50);
        await Until(() => Selection() == 1, "Second matching command selected");
        await EditSelectedAsync();
        Press(Control("CancelEdit"));
        await Until(() => Visible(Control("Browse")) && !(bool)Field(panel, "_busy"), "Cancel reloads matching commands");
        Check(Selection() == 1 && (string)Get(Get(list, "SelectedItem"), "Name") == "Service status",
            "Cancel does not silently redirect the next Enter to the first result");
        var removed = Get(list, "SelectedItem");
        await EditSelectedAsync();
        Call(store, "RemoveCommand", profile, removed);
        Press(Control("CancelEdit"));
        await Until(() => Lines().Length == 1 && !(bool)Field(panel, "_busy"), "Another tab removed the selected command");
        Check(Selection() == -1 && !Enabled("CommandActions"), "A missing selection has no automatic replacement");
        PostSetupKey(13, 0x1c);
        await Task.Delay(150);
        Check(Input() == "" && Visible(panel), "Enter cannot send the remaining command by mistake");
        await InvokeAsync(store, "SaveCommandAsync", profile, removed, CancellationToken.None);
        await InvokeAsync(panel, "RefreshAsync", null, null);
        TypeText("Search", "UPTIME");
        await Until(() => Lines().SequenceEqual(["uptime"]) && RowButton("RunCommand", "uptime") is not null, "Command text search");
        Check(Input() == "", "Opening and searching sent nothing");
        var listHeight = (double)Get(Control("Commands"), "ActualHeight");
        var expected = "";
        for (var i = 1; i <= 5; i++)
        {
            expected += "uptime\r";
            Press(RowButton("RunCommand", "uptime")!);
            await Until(() => Visible(Control("Summary")) && (string)Get(Control("Summary"), "Text") == $"×{i}" &&
                nameOf.Invoke(null, [Control("Summary")]) is string feedback && feedback.Contains("Device status"),
                $"Click {i} accepted by the current row");
            await Until(() => Input() == expected, $"Exactly {i} lines delivered after {i} clicks");
        }
        Check((double)Get(Control("Commands"), "ActualHeight") == listHeight, "Repeat feedback does not move the list");
        Check(Visible(panel) && Lines().Length == 1, "List stays open and filtered");
        TypeText("Search", "status");
        await Until(() => Lines().Length == 2 && Selection() == 0 && SearchFocused(), "Two results ready for repeat");
        PressSearchChord(0x0D, 0x1C, shift: true);
        expected += "uptime\r";
        await Until(() => Input() == expected && Visible(Control("Summary")), "Repeat count appears beside search");
        PostSetupKey(0x28, 0x50);
        await Until(() => Selection() == 1, "Different result selected");
        Check(!Visible(Control("Summary")), "Repeat feedback cannot describe the wrong row");
        PostSetupKey(0x26, 0x48);
        await Until(() => Selection() == 0, "Select the original command for editing");
        await EditSelectedAsync();
        TypeText("CommandText", "uptime -p");
        await Until(() => Enabled("SaveCommand"), "Edit can be saved");
        Press(Control("SaveCommand"));
        await Until(() => Lines().Contains("uptime -p") && Visible(Control("Browse")), "Edited command reloaded");
        Press(Control("AddCommand"));
        await Until(EditorReady, "Blank command form");
        CheckSshFieldName(Control("CommandName"), Control("CommandNameLabel"));
        CheckSshFieldName(Control("CommandText"), Control("CommandTextLabel"));
        Check((string)Get(Control("Heading"), "Text") == "New Command" &&
            (string)Get(Control("CommandNameLabel"), "Text") == "Name" && (string)Get(Control("CommandTextLabel"), "Text") == "Cmd" &&
            Call(panel, "FindName", "Address") is null && Call(panel, "FindName", "Note") is null,
            "Compact command form has no duplicate address or storage warning");
        Check(!Visible(Control("DeleteCommand")), "New commands have no delete action");
        TypeText("CommandText", "hostname");
        Check(!Enabled("SaveCommand"), "A command needs a name before saving");
        TypeText("CommandName", "Device status");
        await Until(() => Visible(Control("Duplicate")) && !Enabled("SaveCommand"), "Duplicate name blocked");
        Call(panel, "UpdateLayout");
        CheckConnectionRows(panel, panel, "CommandName", "CommandText");
        TypeText("CommandName", "Host name");
        await Until(() => Enabled("SaveCommand"), "New name accepted");
        // Start a save synchronously, then move focus before the store task
        // resumes on the dispatcher. Completion must not steal shell input.
        Call(panel, "SaveClick", Control("SaveCommand"), null);
        Call(console, "FocusConsole");
        await Until(() => Lines().Length == 6, "Added a command");
        Check(ConsoleFocused() && !SearchFocused(), "Returning a saved draft to the list preserves console focus");
        FocusGroupControl(search);
        TypeText("Search", "Host name");
        await Until(() => Lines().SequenceEqual(["hostname"]), "New command searchable");
        await EditSelectedAsync();
        Press(Control("DeleteCommand"));
        await Until(() => (bool)Get(tab, "HasDialog"), "Delete needs confirmation");
        await Task.Delay(450);
        Confirm(Dialog(serial));
        await Until(() => Visible(Control("Browse")) && Lines().Length == 0, "Confirmed delete");
        Check(Input() == expected, "Editing, saving and deleting sent nothing");
        TypeText("Search", "uptime");
        await Until(() => Lines().Length == 1, "Filter before switching panels");
        Press(Control("HideCommands"));
        await Until(() => !Visible(panel), "Close filtered command panel");
        Check(!SelectedTool("_commands") && !SelectedTool("_files"), "Closing a panel clears its toolbar selection");
        Press(toggle);
        await Until(() => Visible(panel) && SearchFocused() && !(bool)Field(panel, "_busy") &&
            Lines().Length == 5 && !Lines().Contains("hostname"), "Reopening shows all saved commands");
        const string chain = "hostname && whoami && df -h";
        TypeText("Search", "&&");
        await Until(() => Lines().SequenceEqual([chain]), "Single shell chain selected");
        PressSearchChord(0x0D, 0x1C, shift: true);
        expected += chain + "\r";
        await Until(() => Input() == expected && Visible(panel) && SearchFocused(), "Shift+Enter sends once and stays open");
        PostSetupKey(13, 0x1c);
        expected += chain + "\r";
        await Until(() => Input() == expected && !Visible(panel) && ConsoleFocused(), "Enter sends once, closes and focuses the terminal");
        Press(Field(tab, "_files"));
        await Until(() => !Visible(panel) && Field(tab, "_browser") is not null, "File panel opens independently");
        Check(!SelectedTool("_commands") && SelectedTool("_files"), "File toolbar selection replaces commands");
        var session = Field(tab, "_session");
        Check(!(bool)Call(tab, "SendCommand", session, "hidden")!, "Hidden panel cannot send");
        var browser = Field(tab, "_browser");
        await Until(() => Field(browser, "_folder") is not null, "SFTP works on the same connection");
        var files = Field(browser, "_list");
        object? FileRow(int index) => Call(files, "ContainerFromIndex", index);
        bool Shows(int index, string text) => FileRow(index) is { } row && Tree(row).Any(node =>
            node.GetType().Name == "TextBlock" && (string)Get(node, "Text") == text && (double)Get(node, "ActualWidth") > 0);
        await Until(() => Shows(0, "logs") && Shows(1, "device.json") && Shows(1, "2 B"),
            "SFTP shows the folder, file name and separate file size");
        Check((double)Get(FileRow(0)!, "MinHeight") == 22 && (double)Get(FileRow(1)!, "MinHeight") == 22,
            "Folders and files share the compact row height");
        await CaptureSshToolsAsync(tab, browser, serial);
        for (int i = 0; i < 2; i++)
        {
            Set(files, "SelectedIndex", i);
            var selected = (Array)Call(browser, "Selection")!;
            var menu = Call(browser, "CreateMenu", selected.GetValue(0))!;
            Check(HasAction(menu, "SftpDownload") && HasAction(menu, "SftpRename"),
                "Single file or folder exposes download and rename");
        }
        var parent = Field(browser, "_parent");
        CheckIcon(parent, "\uE72B");
        Check(Visible(parent) && !(bool)Get(parent, "IsEnabled"), "The parent arrow stays disabled at root");
        CheckIcon(Field(browser, "_refresh"), "\uE72C");
        var footer = Get(browser, "Footer");
        var terminal = Get(Field(tab, "_terminal"), "View");
        var height = (double)Get(terminal, "ActualHeight");
        var reading = InvokeAsync(browser, "Navigate", "/logs", false);
        Check(!Visible(footer), "Opening a directory does not insert a footer");
        await reading;
        await Until(() => Visible(Field(browser, "_empty")) && (double)Get(Field(browser, "_empty"), "ActualWidth") > 0,
            "Empty directory hint is in the file panel");
        Check(!Visible(footer) && (double)Get(terminal, "ActualHeight") == height, "Empty folder keeps the terminal height");
        Check((bool)Get(parent, "IsEnabled") && ((Array)Get(files, "ItemsSource")).Length == 0,
            "Empty directory keeps parent navigation separate from file entries");
        Press(parent);
        await Until(() => Shows(1, "device.json") && !Visible(Field(browser, "_empty")) &&
            !(bool)Get(parent, "IsEnabled"), "Returning to root disables the parent arrow");
        Check(!Visible(footer) && (double)Get(terminal, "ActualHeight") == height, "Parent keeps the terminal height");
        var cancelBrowse = Field(browser, "_cancelBrowse");
        Func<CancellationToken, Task> slowRead = token => Task.Delay(5000, token);
        var pending = InvokeAsync(browser, "RunAsync", slowRead, false);
        Check(!Visible(cancelBrowse), "Quick reads do not flash a cancel button");
        await Until(() => Visible(cancelBrowse), "Slow reads can be cancelled from the panel");
        Check(!Visible(footer) && (double)Get(terminal, "ActualHeight") == height, "Slow read keeps the terminal height");
        Press(cancelBrowse);
        await pending;
        Check(!Visible(cancelBrowse) && (bool)Get(Field(browser, "_refresh"), "IsEnabled"), "Cancel restores navigation");
        var filePanel = Get(browser, "Panel");
        Set(filePanel, "Height", 200d);
        pending = InvokeAsync(browser, "ChangeAsync", slowRead, false);
        await Until(() => Visible(cancelBrowse), "Pending change can be cancelled");
        Press(cancelBrowse);
        await pending;
        await CaptureElementAsync(filePanel, "sftp-cancelled.png");
        Check(!(bool)Get(files, "IsEnabled") && Visible(Field(browser, "_empty")),
            "A cancelled change invalidates stale files");
        Set(filePanel, "Height", double.NaN);
        Press(Field(browser, "_refresh"));
        await Until(() => (bool)Get(files, "IsEnabled") && Shows(1, "device.json"), "Refresh restores list actions");
        Set(files, "SelectedIndex", 1);
        var priorFile = Get(files, "SelectedItem");
        Press(toggle);
        await Until(() => Visible(panel) && !Visible(Get(browser, "Panel")) && SearchFocused(),
            "Quick commands borrow the file dock");
        Check(!SelectedTool("_files") && SelectedTool("_commands"), "Only the visible dock is highlighted");
        Check(!(bool)Get(tab, "CanFocusFiles"), "A late SFTP reveal cannot take focus from quick commands");
        Check(!(bool)Call(tab, "SendCommand", session, "uptime\rreboot")!, "Multiline command rejected");
        Press(Control("HideCommands"));
        await Until(() => !Visible(panel) && Visible(Get(browser, "Panel")), "Dismissing commands restores the file browser");
        Check((bool)Get(tab, "CanFocusFiles") && SelectedTool("_files") && !SelectedTool("_commands"),
            "SFTP regains its highlight and can receive focus again");
        Check(priorFile is not null && ReferenceEquals(Get(files, "SelectedItem"), priorFile),
            "Returning to files preserves selection");
        Press(Field(tab, "_files"));
        await Until(() => !Visible(Get(browser, "Panel")), "Close file browser");
        await CheckSshPasteAsync(tab, Input);
        var logDirectory = Path.Combine(Setting("ROOT"), "output");
        var logAction = nameOf.Invoke(null, [Tool("_log")]);
        var logFile = await StartSshLogAsync(tab, logDirectory, capture: true);
        Check(SelectedTool("_log") && !Equals(nameOf.Invoke(null, [Tool("_log")]), logAction),
            "Recording changes the log action and highlights it");
        await CheckLoggedOutputAsync(tab, logFile, "before reconnect 한글\r\n" + string.Concat(Enumerable.Repeat("ok\r\n", 5100)));
        var web = Get(terminal, "CoreWebView2");
        async Task<string> Script(string code) => await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", code)!;
        const string editing = "document.activeElement === document.querySelector('#query') && document.activeElement.value === 'needle'";
        Press(Field(tab, "_find"));
        await Task.Delay(250);
        await Script("document.querySelector('#query').value='needle'");
        await CheckInactiveTerminalAsync(host, serial, tab, Input);
        await Task.Delay(250);
        Check(await Script(editing) == "true", "Returning to the tab keeps search focus");
        Check((bool)Call(session, "TrySend", "abort")!, "Request transport loss");
        await Until(() => Field(tab, "_retry") is not null, "Lost transport enters reconnect wait");
        await Until(() => Field(tab, "_session") is { } next && next != session, "New verified session after connection loss");
        await Task.Delay(250);
        Check(await Script(editing) == "true", "Automatic reconnect preserves search focus and text");
        await CheckLoggedOutputAsync(tab, logFile, "after reconnect");
        var saved = ReadActiveLog(logFile);
        Check(saved.Contains("before reconnect 한글") && !saved.Contains("abort") && !saved.Contains("uptime") &&
            saved.Contains("\u001b[5n"),
            "The log retains earlier output and excludes non-echoed input and history");
        Press(Named(tab, "SshLog"));
        await Until(() => CanOpenExclusively(logFile), "Stop logging closes the file while SSH stays connected");
        await Until(() => !SelectedTool("_log") && Equals(nameOf.Invoke(null, [Tool("_log")]), logAction),
            "Stopping restores the start action");
        var second = await StartSshLogAsync(tab, logDirectory, capture: false);
        await CheckLoggedOutputAsync(tab, second, "new file");
        Check(File.ReadAllText(logFile) == saved && !ReadActiveLog(second).Contains("before reconnect"),
            "Each start writes to a separate file");
        Call(tab, "ReportError", "Test warning");
        Check(Visible(status) && (string)Get(status, "Text") == "Test warning", "Warnings visible while connected");
        Press(Field(tab, "_disconnect"));
        await Until(() => Field(tab, "_connection") is null, "Disconnected");
        Check(CanOpenExclusively(second) && !(bool)Get(Named(tab, "SshLog"), "IsEnabled"),
            "Disconnect drains and closes logging");
        Check(Visible(status) && (string)Get(status, "Text") != "Test warning", "Disconnected status visible");
        Check(Field(tab, "_commandPanel") is null && !(bool)Call(tab, "SendCommand", session, "stale")!,
            "Disconnected panel removed and stale send blocked");
        await CheckSavedPasswordAsync(host, serial, tab, store, profile);
    }

    private static async Task CheckSavedPasswordAsync(object host, object serial, object tab, object store, object profile)
    {
        var connecting = InvokeAsync(tab, "ShowConnectionAsync");
        await Task.Delay(450);
        var setup = Dialog(serial);
        var connectName = Xaml("Automation.AutomationProperties").GetMethod("GetName")!.Invoke(null, [Field(tab, "_connect")]);
        Check(connectName is string { Length: > 0 } && Equals(connectName, Get(setup, "PrimaryButtonText")),
            "Reconnect dialog uses the localized action name, not the icon content");
        var password = Named(setup, "SshSecret");
        var forget = Named(setup, "SshForgetPassword");
        await Until(() => Get(forget, "Visibility").ToString() == "Visible", "Reconnect finds the saved password");
        Check((string)Get(password, "Password") == "" && (string)Get(password, "PlaceholderText") != "",
            "The saved password cannot be revealed in the password box");
        await CaptureElementAsync(Named(setup, "BackgroundElement"), "ssh-saved-password.png");
        var user = Named(setup, "SshUser");
        Set(user, "Text", "other");
        await Until(() => (bool)Get(setup, "IsPrimaryButtonEnabled") && (string)Get(password, "PlaceholderText") == "",
            "Changing accounts clears the saved login");
        Set(user, "Text", "test");
        await Until(() => (bool)Get(setup, "IsPrimaryButtonEnabled") && (string)Get(password, "PlaceholderText") != "",
            "Restoring the account restores password use");
        Set(password, "Password", "incorrect-sample");
        var remember = Named(setup, "SshRememberPassword");
        await Until(() => Get(remember, "Visibility").ToString() == "Visible" && !(bool)Get(remember, "IsChecked"),
            "Replacing a saved password needs new consent");
        Set(remember, "IsChecked", true);
        Confirm(setup);
        await connecting;
        await Until(() => Field(tab, "_connection") is null && Field(tab, "_failure") is not null,
            "Rejected login cannot replace the stored password");

        Call(host, "AddNew");
        await Task.Delay(450);
        setup = Dialog(serial);
        Set(Named(setup, "NewSshTab"), "IsChecked", true);
        await Until(() => Tree(setup).Any(node => node.GetType().Name == "Button" &&
            (string)Get(node, "Name") == "SshRecent" && (double)Get(node, "ActualWidth") > 0),
            "New tab has arranged the SSH shortcuts");
        var recent = Named(setup, "SshRecent");
        await Until(() => (bool)Get(recent, "IsEnabled"), "Recent logins ready in new tab");
        Press(recent);
        var menu = Get(recent, "Flyout");
        await Until(() => (bool)Get(menu, "IsOpen"), "Recent logins opened");
        var item = ((IEnumerable)Get(menu, "Items")).Cast<object>().First();
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), item)!, "Invoke");
        await Until(() => !(bool)Get(menu, "IsOpen") && (bool)Get(setup, "IsPrimaryButtonEnabled") &&
            (string)Get(Named(setup, "SshSecret"), "PlaceholderText") != "", "Recent login finds the saved password");
        Confirm(setup);
        await Until(() => Field(host, "_active") != tab, "New SSH tab opened");
        tab = Field(host, "_active");
        await Until(() => Field(tab, "_session") is not null, "Original saved password authenticates in a new tab");
        await CheckClosingShellAsync(tab);
        var editing = InvokeAsync(tab, "ShowConnectionAsync");
        await Task.Delay(450);
        setup = Dialog(serial);
        forget = Named(setup, "SshForgetPassword");
        await Until(() => Get(forget, "Visibility").ToString() == "Visible", "Saved password can be removed");
        Press(forget);
        await Until(() => Get(forget, "Visibility").ToString() == "Collapsed" &&
            !(bool)Call(store, "HasPassword", profile)!, "Forget removes the password without connecting");
        Call(setup, "Hide");
        await editing;
    }

    private static async Task CheckCancelledHostPromptAsync(object host, object serial, object tab)
    {
        var type = Get(tab, "Profile").GetType().Assembly.GetType("SerialMonitor.Ssh.HostKeyPrompt")!;
        var prompt = Activator.CreateInstance(type, "127.0.0.1:2222", "Test host key", null)!;
        using var cancel = new CancellationTokenSource();
        var pending = (Task<bool>)Call(tab, "ConfirmKeyAsync", prompt, cancel.Token)!;
        await Until(() => (bool)Get(tab, "HasDialog"), "Host confirmation shown");
        await Task.Delay(400);
        await cancel.CancelAsync();
        try { Check(!await pending, "A cancelled prompt cannot approve the key"); }
        catch (OperationCanceledException) { }
        await Until(() => !(bool)Get(host, "Blocked"), "Cancelling the connection releases the host confirmation");
        Call(host, "Cycle", false);
        Check(Field(host, "_active") == serial, "Tab switch works after a cancelled host confirmation");
        Call(host, "Select", tab);
    }

    private static async Task CheckClosingShellAsync(object tab)
    {
        var session = Field(tab, "_session");
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        async Task<string> Script(string js) =>
            await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("SM_TEST_SSH_ROOT")!, "closing-shell");
        await InvokeAsync(tab, "StartLogAsync", session, directory);
        // Keep displaying bytes but withhold xterm's completion callback.
        await Script("const write = terminal.write.bind(terminal); terminal.write = bytes => write(bytes); true");
        Check((bool)Call(session, "TrySend", "final-output")!, "Request final bytes and remote shell close");
        await Until(() => Field(tab, "_connection") is null, "Remote exit does not wait for the missing frame acknowledgement");
        Check(Field(tab, "_failure") is null && !(bool)Call(session, "TrySend", "late")!,
            "Remote exit closes input without a display timeout");
        var path = Directory.GetFiles(directory, "*.log").Single();
        Check(CanOpenExclusively(path) && File.ReadAllText(path).Contains("last line before exit"),
            "Final SSH output is durable even with a missing acknowledgement");
        Check(await Script("Array.from({length:terminal.buffer.active.length},(_,i)=>terminal.buffer.active.getLine(i).translateToString(true)).join(' ').includes('last line before exit')") == "true",
            "Last output still reached xterm before disconnect");
    }
}

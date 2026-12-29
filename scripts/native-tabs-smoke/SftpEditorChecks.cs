using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    private static async Task GoToEditorLineAsync(object serial, object editor, int line, bool capture, int? current = null)
    {
        await Until(() => (bool)Get(editor,"HasDialog"), "Go to line dialog opened");
        await Task.Delay(350);
        var dialog = Dialog(serial);
        var entry = Named(dialog, "SftpLineNumber");
        if (current.HasValue)
            Check((string)Get(entry, "Text") == current.Value.ToString(), "Go to line starts at the active selection end");
        Set(entry, "Text", "0");
        await Until(() => !(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Zero is not a valid line number");
        Set(entry, "Text", "9000000");
        await Task.Delay(60);
        Check(!(bool)Get(dialog, "IsPrimaryButtonEnabled"), "Line past end is rejected");
        Set(entry, "Text", line.ToString());
        await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Destination line is valid");
        if (capture) await CaptureElementAsync(Named(dialog, "BackgroundElement"), "sftp-go-line.png");
        Confirm(dialog);
        await Until(() => !(bool)Get(editor,"HasDialog"), "Line dialog closed");
        await Task.Delay(260);
    }

    private static async Task CheckRemoteEditorAsync(object tab, object browser, object files, object serial)
    {
        var root = Environment.GetEnvironmentVariable("SM_TEST_SSH_ROOT")!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "files", "config"));
        var path = Path.Combine(folder.FullName, "sensor.json");
        var source = """
            {
              "device": "sensor-hub",
              "enabled": true,
              "location": "시험실 1",
              "serial": {
                "port": "/dev/ttyS1",
                "baudRate": 115200,
                "parity": "none"
              },
              "channels": [
                { "id": 1, "name": "temperature", "unit": "°C" },
                { "id": 2, "name": "humidity", "unit": "%" }
              ],
              "pollIntervalMs": 1000,
              "timeoutMs": 500,
              "retries": 3,
              "logging": {
                "level": "info",
                "path": "/var/log/sensor.log"
              }
            }
            """.ReplaceLineEndings("\n") + "\n";
        await File.WriteAllTextAsync(path, source);
        await InvokeAsync(browser, "Navigate", "/config", false);
        var host = Field(tab, "_host");
        await Until(() => Call(files, "ContainerFromIndex", 0) is { } row && (string)Get(Get(row, "Content"), "Name") == "sensor.json",
            "Editor entry realized");
        Set(files, "SelectedIndex", 0);
        FocusGroupControl(Call(files, "ContainerFromIndex", 0)!);
        await Task.Delay(200);
        PostSetupKey(13, 0x1c);
        await Until(() => Field(host, "_active").GetType().Name == "RemoteEditorTab", "Enter opens a remote file in its own tab");
        var editor = Field(host, "_active");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        object Control(string name) => Named(editor, name);
        bool Dirty() => (bool)Get(editor, "Dirty");
        bool Busy() => (bool)Get(editor, "Busy");
        await Until(() => (bool)Get(Control("ReloadButton"), "IsEnabled"), "Editor initialized");
        Check(!Tree(editor).Any(node => node.GetType().Name == "Button" && (string)Get(node, "Name") == "FindButton"),
            "Editor search needs no toolbar button");
        var web = Get(Control("Editor"), "CoreWebView2");
        async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
        const string doc = "CodeMirror.EditorView.findFromDOM(document.querySelector('.cm-content'))";
        async Task Replace(string text) => await Script("((v) => v.dispatch({changes:{from:0,to:v.state.doc.length,insert:" +
            JsonSerializer.Serialize(text) + "}}))(" + doc + ")");
        async Task CaptureEditor(string name)
        {
            await Task.Delay(350);
            await CaptureElementAsync(Control("Toolbar"), name + "-toolbar.png");
            using var stream = new InMemoryRandomAccessStream();
            var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
            var format = Enum.Parse(capture.GetParameters()[0].ParameterType, "Png");
            await (IAsyncAction)capture.Invoke(web, [format, stream])!;
            await WritePngAsync(stream, name + ".png");
        }
        Check(JsonSerializer.Deserialize<string>(await Script(doc + ".state.doc.toString()")) == source &&
            !Dirty() && !(bool)Get(Control("SaveButton"), "IsEnabled"), "Loaded the exact remote text without edits");
        var maxBytes = (int)Field(editor, "_file").GetType().GetField("MaxBytes")!.GetRawConstantValue()!;
        var full = source.PadRight(maxBytes - (System.Text.Encoding.UTF8.GetByteCount(source) - source.Length));
        await File.WriteAllTextAsync(path, full);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => Get(Control("SaveButton"), "Visibility").ToString() == "Collapsed" && !Busy(),
            "Reload makes a file at the size limit read-only");
        await CaptureEditor("sftp-read-only");
        Check((bool)Get(Control("ReloadButton"), "IsEnabled") && await Script(doc + ".state.readOnly") == "true",
            "Read-only mode leaves reload available");
        await Replace("attempted edit");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && !Busy() && (string)Get(Control("Notice"), "Text") == "" &&
            await Script(doc + ".state.doc.length") == full.Length.ToString() && File.ReadAllText(path) == full,
            "Read-only input and save leave both copies unchanged without a warning");
        await File.WriteAllTextAsync(path, source);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => Get(Control("SaveButton"), "Visibility").ToString() == "Visible" && !Busy(),
            "Reload restores editing after a file shrinks");
        Call(host, "Select", tab);
        await InvokeAsync(browser, "Navigate", "/config", false);
        Set(files, "SelectedIndex", 0);
        await InvokeAsync(browser, "OpenItemAsync", ((Array)Call(browser, "Selection")!).GetValue(0));
        Check(Field(host, "_active") == editor, "Opening the same file selects the existing editor");
        var edited = source.Replace("1000", "1500");
        await Replace(edited);
        await Until(Dirty, "Editing marks the tab dirty");
        Check(!Tree(Control("Toolbar")).Any(node => node.GetType().Name == "CheckBox"),
            "No backup option in the editor toolbar");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'g', ctrlKey:true}))");
        await GoToEditorLineAsync(serial, editor, 4, true);
        Check(await Script("remoteEditor.lines()[0]") == "4" && Dirty(), "Ctrl+G moved CodeMirror without losing edits");
        await CaptureEditor("sftp-editor");
        await InvokeAsync(browser, "Navigate", "/", false);
        var tabItem = ((System.Collections.IDictionary)Field(host, "_items"))[editor]!;
        var flyout = Get(tabItem, "ContextFlyout");
        Call(flyout, "ShowAt", tabItem);
        var presenter = await WaitForMenuAsync(editor, "Editor tab context menu opened");
        var reveal = Named(presenter,"SftpReveal");
        Check((bool)Get(reveal, "IsEnabled"), "Reveal original file action enabled");
        await CaptureElementAsync(presenter, "sftp-editor-menu.png");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), reveal)!, "Invoke");
        await Until(() => Field(host, "_active") == tab && !(bool)Get(browser,"Busy") &&
            (string)Get(Field(browser,"_path"),"Text") == "/config" && (int)Get(files,"SelectedIndex") == 0,
            "Original tab opens the exact parent and selects the source");
        Call(host, "Select", editor);
        Check(Dirty() && JsonSerializer.Deserialize<string>(await Script(doc + ".state.doc.toString()")) == edited,
            "Opening source folder preserves local edits");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await CaptureEditor("sftp-editor-light");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'f',ctrlKey:true}))");
        await Task.Delay(250);
        Check(await Script("!!document.querySelector('.find input')") == "true", "Ctrl+F opens file search");
        await Script("document.querySelector('.find input').value='sensor'; document.querySelector('.find input').dispatchEvent(new Event('input'))");
        await CaptureEditor("sftp-editor-find");
        await Script("CodeMirror.closeSearchPanel(" + doc + ")");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await Until(() => !Busy() && !Dirty(), "Ctrl+S saves through SFTP");
        Check(File.ReadAllText(path) == edited && folder.GetFiles().Length == 1, "Save does not leave extra files");
        await Script("document.querySelector('.cm-content').dispatchEvent(new KeyboardEvent('keydown'," +
            "{key:'z',code:'KeyZ',keyCode:90,ctrlKey:true,bubbles:true,cancelable:true}))");
        await Until(Dirty, "Ctrl+Z works after saving");
        Check(JsonSerializer.Deserialize<string>(await Script(doc + ".state.doc.toString()")) == source &&
            File.ReadAllText(path) == edited, "Undo changes only the open document");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await Until(() => !Busy() && !Dirty(), "Save after undo");
        Check(File.ReadAllText(path) == source && folder.GetFiles().Length == 1, "Undo and save restored the remote original");
        await Replace("local edits");
        await Until(Dirty, "Edit again");
        File.WriteAllText(path, "other writer");
        Press(Control("SaveButton"));
        await Until(() => !Busy() && Get(Control("Notice"), "Text").ToString() is { Length: > 0 },
            "Conflicting remote edit reported");
        Check(Dirty() && File.ReadAllText(path) == "other writer", "Conflicting changes are never overwritten");
        var conflictNotice = (string)Get(Control("Notice"), "Text");
        await CaptureElementAsync(Control("Notice"), "sftp-editor-conflict.png");
        var limit = $"{maxBytes / (1024 * 1024)} MiB";
        await Script("((v) => v.dispatch({changes:{from:0,to:v.state.doc.length,insert:'한'.repeat(" +
            (maxBytes / 3 + 1) + ")}}))(" + doc + ")");
        await Until(() => ((string)Get(Control("Notice"), "Text")).Contains(limit), "Reject oversized UTF-8 input");
        Check(await Script(doc + ".state.doc.toString()") == "\"local edits\"" && Dirty() &&
            ((string)Get(Control("Notice"), "Text")).Contains(conflictNotice), "Size warning preserves edits and conflict");
        await Replace("smaller edit");
        await Until(() => (string)Get(Control("Notice"), "Text") == conflictNotice, "A valid edit clears only the size warning");
        var close = InvokeAsync(host, "CloseTabAsync", editor);
        await Until(() => (bool)Get(editor, "HasDialog"), "Closing dirty tab asks before discarding changes");
        await Task.Delay(400);
        Call(Dialog(serial), "Hide");
        await close;
        Check(Field(host, "_active") == editor && Dirty(), "Cancelled close keeps edits");
        Press(Control("ReloadButton"));
        await Until(() => (bool)Get(editor, "HasDialog"), "Reload also confirms replacing edits");
        await Task.Delay(400);
        Confirm(Dialog(serial));
        await Until(() => !Busy() && !Dirty(), "Reload replaces the local snapshot");
        await Task.Delay(200);
        Check(await Script(doc + ".state.doc.toString()") == "\"other writer\"", "Reload reads the latest version");
        var savedStatus = (string)Get(Control("StateLabel"), "Text");
        File.WriteAllText(Path.Combine(root, "hold-on-save"), "");
        await Replace("confirmed after cancel");
        await Until(Dirty, "Edit before late cancellation");
        Press(Control("SaveButton"));
        await Until(() => File.Exists(Path.Combine(root, "editor-ui")), "Server replaced the file before answering");
        Press(Control("CancelOperation"));
        await Until(() => Busy() && (bool)Get(Field(editor, "_operation"), "IsCancellationRequested"),
            "Cancel while waiting for the rename reply");
        File.WriteAllText(Path.Combine(root, "editor-ui.release"), "");
        await Until(() => !Busy() && !Dirty(), "Late cancellation still confirms the remote save");
        Check(File.ReadAllText(path) == "confirmed after cancel" && (string)Get(Control("StateLabel"), "Text") == savedStatus &&
            (string)Get(Control("Notice"), "Text") == "", "Confirmed save does not report cancellation");
        File.WriteAllText(Path.Combine(root, "remove-on-save"), "");
        await Replace("new content");
        await Until(Dirty, "Edit before a post-rename verification failure");
        Press(Control("SaveButton"));
        await Until(() => !Busy() && !File.Exists(path) && (string)Get(Control("Notice"), "Text") != "",
            "Unverified replacement shows an editor notice");
        await CaptureElementAsync(Control("Notice"), "sftp-editor-unconfirmed.png");
        await CaptureElementAsync(Control("Toolbar"), "sftp-editor-unconfirmed-toolbar.png");
        Check(Dirty() && (string)Get(Control("Notice"), "Text") != conflictNotice &&
            (string)Get(Control("StateLabel"), "Text") != savedStatus &&
            await Script(doc + ".state.doc.toString()") == "\"new content\"",
            "Unconfirmed save keeps edits and differs from a pre-save conflict");
        var discard = InvokeAsync(host, "CloseTabAsync", editor);
        await Until(() => (bool)Get(editor, "HasDialog"), "Unconfirmed save still prompts before close");
        await Task.Delay(400);
        Confirm(Dialog(serial));
        await discard;
        Call(host, "Select", tab);
        await CheckPlainDocumentAsync(tab, browser, files, folder, host, serial);
        await InvokeAsync(browser, "Navigate", "/", false);
        folder.MoveTo(Path.Combine(root, "sample-config"));
        await InvokeAsync(browser, "Navigate", "/", false);
    }

    private static async Task CheckPlainDocumentAsync(object tab, object browser, object files,
        DirectoryInfo folder, object host, object serial)
    {
        var path = Path.Combine(folder.FullName, "main.c");
        const string code = "#define RATE 100\r\n\t// 한글 🐈\r\n\r\nint rate = RATE;\r\n";
        var original = System.Text.Encoding.UTF8.GetBytes("\uFEFF" + code);
        await File.WriteAllBytesAsync(path, original);
        await InvokeAsync(browser, "Navigate", "/config", false);
        Set(files, "SelectedIndex", 0);
        var entry = ((Array)Call(browser, "Selection")!).GetValue(0)!;
        await InvokeAsync(browser, "OpenItemAsync", entry);
        var highlighted = Field(host, "_active");
        await Until(() => (bool)Field(highlighted, "_ready"), "Default C editor loaded");
        var core = Get(Named(highlighted, "Editor"), "CoreWebView2");
        async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(core, "ExecuteScriptAsync", js)!;
        Check(await Script("document.querySelector('#format').textContent.startsWith('C ')") == "true",
            "A C extension selects the source language");
        await Task.Delay(250);
        var colors = await Script("new Set([...document.querySelectorAll('.cm-line span')].map(el => getComputedStyle(el).color)).size");
        Check(int.Parse(colors) >= 3, "Default C view distinguishes directives, comments and types");
        Check(!(bool)Get(highlighted, "Dirty") && File.ReadAllBytes(path).SequenceEqual(original),
            "Highlighting alone preserves BOM, Korean comments and CRLF");
        await InvokeAsync(host, "CloseTabAsync", highlighted);
        Call(host, "Select", tab);
        await Until(() => Call(files, "ContainerFromIndex", 0) is not null, "C file row visible again");
        FocusGroupControl(Call(files, "ContainerFromIndex", 0)!);
        PostSetupKey(0x5d, 0x5d);
        var actions = await WaitForMenuAsync(files, "Source file context menu opened");
        await CaptureElementAsync(actions, "sftp-source-actions.png");
        var openPlain = Named(actions, "SftpPlain");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), openPlain)!, "Invoke");
        await Until(() => Field(host, "_active") != tab, "Plain text action opens a new editor");
        var editor = Field(host, "_active");
        await Until(() => (bool)Field(editor, "_ready"), "Native editor ready");
        Check(!Tree(editor).Any(node => node.GetType().Name == "WebView2"), "Plain text stays on the native editor");
        var plain = Field(editor, "_plain");
        var text = Named(plain, "PlainText");
        string Content() => (string)Get(text, "Text");
        bool Dirty() => (bool)Get(editor, "Dirty");
        string Notice() => (string)Get(Named(editor, "Notice"), "Text");
        async Task UndoAsync() => await PressControlKeyAsync(0x5a, 0x2c);
        async Task RedoAsync() => await PressControlKeyAsync(0x59, 0x15);
        var oversized = new string('한', 350000);
        void RejectPaste()
        {
            var before = Content();
            var dirty = Dirty();
            Call(text, "Select", 0, 0);
            Set(text, "SelectedText", oversized);
            Check(Content() == before && Dirty() == dirty, "Rejected paste leaves the document and dirty state unchanged");
            Check(Notice().Contains("MiB") && Get(Named(editor, "Notice"), "Visibility").ToString() == "Visible",
                "Every oversized paste shows the size limit");
        }
        Check(Content() == code.Replace("\r\n", "\r") && !Dirty(), "CRLF source and tabs survived the native load");
        Check(!(bool)Get(text, "CanUndo"), "Opening a document is not an edit");
        FocusGroupControl(text);
        await PressControlKeyAsync(0x47, 0x22);
        await GoToEditorLineAsync(serial, editor, 4, false);
        Check((int)Get(text,"SelectionStart") == Content().IndexOf("int rate", StringComparison.Ordinal) &&
            !Dirty() && ((string)Get(Named(plain,"Position"),"Text")).Contains("4"), "Native Ctrl+G moves to the line without editing");
        await CaptureElementAsync(plain, "sftp-cursor.png");
        var anchor = Content().IndexOf("int rate", StringComparison.Ordinal);
        await PressControlKeyAsync(0x23, 0x4f, shift: true); // Ctrl+Shift+End
        await CaptureElementAsync(plain, "sftp-selection-end.png");
        Check((int)Get(text, "SelectionStart") == anchor && (int)Get(text, "SelectionLength") == Content().Length - anchor,
            "Forward selection starts on line four and ends on the blank last line");
        Check(((string)Get(Named(plain, "Position"), "Text")).Contains("5"), "Position follows the caret to line five");
        await PressControlKeyAsync(0x24, 0x47, shift: true); // Ctrl+Shift+Home
        Check((int)Get(text, "SelectionStart") == 0 && (int)Get(text, "SelectionLength") == anchor,
            "Reversing a selection preserves its anchor");
        await PressControlKeyAsync(0x23, 0x4f, shift: true);
        Press(Named(plain, "JumpToLine"));
        await GoToEditorLineAsync(serial, editor, 1, false, current: 5);
        Check((int)Get(text, "SelectionStart") == 0, "Position button jumps back to the first line");
        Call(text, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        await PressQuickFindAsync();
        var query = Named(plain, "Query");
        await Until(() => Get(query, "FocusState").ToString() != "Unfocused", "Ctrl+F focuses native search");
        Set(query, "Text", "missing");
        Press(Named(plain, "Next"));
        await Until(() => Get(Named(plain, "NoMatches"), "Visibility").ToString() == "Visible", "No match reported");
        Call(query, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        Set(query, "Text", "rate");
        PostSetupKey(13, 0x1c);
        await Until(() => (string)Get(text, "SelectedText") == "RATE", "Search ignores case");
        Press(Named(plain, "Previous"));
        await Until(() => (int)Get(text, "SelectionStart") == Content().LastIndexOf("RATE", StringComparison.Ordinal),
            "Previous wraps to the last match");
        await CaptureElementAsync(plain, "source-search.png");
        PostSetupKey(27, 1);
        await Until(() => Get(Named(plain, "FindRow"), "Visibility").ToString() == "Collapsed", "Esc closes native search");
        Call(text, "SelectAll");
        Set(text, "SelectedText", "");
        await Until(Dirty, "Empty document marked modified");
        await Task.Delay(80);
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }), "Empty save retains BOM");
        await UndoAsync();
        await Until(Dirty, "Native undo after save");
        RejectPaste();
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && Notice() == "" && File.ReadAllBytes(path).SequenceEqual(original),
            "Undo and save restores exact bytes and clears the size warning");
        Call(text, "Select", 0, 1);
        Set(text, "SelectedText", "X");
        var edited = Content();
        Check(Dirty() && edited.StartsWith("Xdefine"), "One character replaced");
        RejectPaste();
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && Notice() == "", "Save clears a warning without losing the valid change");
        RejectPaste();
        await UndoAsync();
        Check(Dirty() && Content() == code.Replace("\r\n", "\r"), "Ctrl+Z restores the source after rejected paste and save");
        await RedoAsync();
        Check(!Dirty() && Content() == edited, "Ctrl+Y restores the saved content");
        var menu = Get(text, "ContextFlyout");
        Call(plain, "PopulateMenu", menu);
        var items = ((System.Collections.IEnumerable)Get(menu, "Items")).Cast<object>().ToArray();
        Check((bool)Get(items[0], "IsEnabled") && !(bool)Get(items[1], "IsEnabled") &&
            !string.IsNullOrEmpty((string)Get(items[0], "Text")), "Context menu uses the document's undo/redo state");
        RejectPaste();
        await File.WriteAllTextAsync(path, "externally modified");
        Call(text, "SelectAll");
        Set(text, "SelectedText", "local changes");
        Check(Dirty() && Notice() == "", "An accepted edit clears the new size warning");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(Dirty() && File.ReadAllText(path) == "externally modified" && Content() == "local changes",
            "Native edits survive a save conflict");
        var conflict = Notice();
        await UndoAsync();
        await Until(() => !Dirty(), "Undo conflict edits");
        RejectPaste();
        Check(conflict.Length > 0 && Notice().EndsWith(conflict, StringComparison.Ordinal),
            "Size warning preserves a pending conflict");
        Set(text, "SelectedText", "x");
        Check(Dirty() && Notice() == conflict, "Clearing the size warning retains the conflict alone");
        await UndoAsync();
        await Until(() => !Dirty(), "Undo the accepted edit");
        await InvokeAsync(editor, "ChangeAsync", true);
        Check(Content() == "externally modified" && !Dirty() && !(bool)Get(text, "CanUndo"),
            "Reload resets native history");
        await File.WriteAllTextAsync(path, "\uFEFFint x;\r\n");
        await InvokeAsync(editor, "ChangeAsync", true);
        await CheckWindowedSourceAsync(editor, plain, text, path);
        await File.WriteAllTextAsync(path, new string('x', 1048576));
        await InvokeAsync(editor, "ChangeAsync", true);
        Check((bool)Get(Field(editor, "_file"), "IsReadOnly") && Field(editor, "_plain") is null &&
            Get(Named(editor, "SaveButton"), "Visibility").ToString() == "Collapsed",
            "Source growing to the read-only threshold switches to the viewer");
        Check(Content().Length == 0 && !(bool)Get(text, "CanUndo"), "Detached editor retains no buffer or undo history");
        await InvokeAsync(host, "CloseTabAsync", editor);
        Call(host, "Select", tab);
    }

    private static async Task CheckWindowedSourceAsync(object editor, object plain, object box, string path)
    {
        var sample = string.Concat(Enumerable.Repeat("int sensor = 123;\r", 24000));
        string Document() => (string)Call(Field(plain, "_document"), "Snapshot")!;
        bool Dirty() => (bool)Get(editor, "Dirty");
        void Focus() => Call(box, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
        Focus();
        await PressControlKeyAsync(0x41, 0x1e); // Ctrl+A
        // Feed a real text data package through the Paste handler without
        // replacing anything on the system clipboard.
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(sample.Replace("\r", "\r\n"));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await InvokeAsync(plain, "PasteAsync", package.GetView());
        var insertMs = timer.ElapsedMilliseconds;
        await Task.Delay(16);
        var tickMs = timer.ElapsedMilliseconds;
        await Until(() => !(bool)Field(plain, "_pending"), "Bulk edit drawn");
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, "bulk-edit.json"),
            JsonSerializer.Serialize(new { lines = 24000, chars = sample.Length, insertMs, tickMs }));
        var expected = sample.Replace('\r', '\n');
        Check(Dirty() && Document() == expected && ((string)Get(box, "Text")).Length < 16384,
            "24,000 lines accepted without laying out the pasted document");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(
            "\uFEFF" + sample.Replace("\r", "\r\n"))), "Bulk save preserves BOM and CRLF");
        Focus();
        await PressControlKeyAsync(0x24, 0x47); // Ctrl+Home
        Check((int)Field(plain, "_start") == 0, "Home reaches beginning of full document");
        Call(plain, "ScrollToRow", 11980, false);
        await Task.Delay(140);
        Check(Math.Abs((int)Field(plain, "_top") - 11980) <= 2, "Scrollbar reaches the middle");
        var scroll = Field(plain, "_scroll");
        var bottom = (double)Get(scroll, "ScrollableHeight");
        Call(scroll, "ChangeView", null, bottom - 16d, null, true);
        await Task.Delay(120);
        Check((int)Field(plain, "_top") > 12010 && Document() == expected && !Dirty(),
            "Scrolling through a window boundary keeps the document intact");
        Call(box, "Select", 50 * 18 + 5, 0);
        await Task.Delay(60);
        var at = (int)Field(plain, "_start");
        Check(at > 200000 && at < 230000, "Selection uses document coordinates");
        Set(box, "SelectedText", "\t한글 🐈");
        Check(Document() == expected.Insert(at, "\t한글 🐈"), "Mid-file edit keeps off-screen bytes");
        await PressControlKeyAsync(0x23, 0x4f); // Ctrl+End
        Check((int)Field(plain, "_start") == Document().Length, "End reaches the final blank line");
        await PressControlKeyAsync(0x5a, 0x2c);
        Check(!Dirty() && Document() == expected, "Undo across windows reaches the saved version");
        await PressControlKeyAsync(0x5a, 0x2c);
        Check(Dirty() && Document() == "int x;\n", "Undo restores pre-paste source after save");
        await PressControlKeyAsync(0x59, 0x15);
        Check(!Dirty() && Document() == expected, "Redo restores all 24,000 rows");
        await PressControlKeyAsync(0x41, 0x1e);
        Set(box, "SelectedText", "short");
        await Until(() => !(bool)Field(plain, "_pending"), "Entire selection replaced");
        Check(Document() == "short", "Ctrl+A replacement includes off-screen rows");
        await PressControlKeyAsync(0x5a, 0x2c);
        Check(!Dirty() && Document() == expected, "Undo full selection replacement");
    }
}

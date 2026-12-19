using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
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
        Set(files, "SelectedIndex", 0);
        Call(files, "Focus", Enum.Parse(Xaml("FocusState"), "Programmatic"));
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
        await CaptureEditor("sftp-editor");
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
        await CheckPlainDocumentAsync(tab, browser, files, folder, host);
        await InvokeAsync(browser, "Navigate", "/", false);
        folder.MoveTo(Path.Combine(root, "sample-config"));
        await InvokeAsync(browser, "Navigate", "/", false);
    }

    private static async Task CheckPlainDocumentAsync(object tab, object browser, object files,
        DirectoryInfo folder, object host)
    {
        var path = Path.Combine(folder.FullName, "main.c");
        const string code = "#define RATE 100\r\n\t// 한글 🐈\r\n\r\nint rate = RATE;\r\n";
        var original = System.Text.Encoding.UTF8.GetBytes("\uFEFF" + code);
        await File.WriteAllBytesAsync(path, original);
        await InvokeAsync(browser, "Navigate", "/config", false);
        Set(files, "SelectedIndex", 0);
        await InvokeAsync(browser, "OpenItemAsync", ((Array)Call(browser, "Selection")!).GetValue(0));
        var editor = Field(host, "_active");
        await Until(() => (bool)Field(editor, "_ready"), "Native editor ready");
        var plain = Field(editor, "_plain");
        var text = Named(plain, "PlainText");
        string Content() => (string)Get(text, "Text");
        bool Dirty() => (bool)Get(editor, "Dirty");
        string Notice() => (string)Get(Named(editor, "Notice"), "Text");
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
        Call(text, "Undo");
        await Until(Dirty, "Native undo after save");
        RejectPaste();
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && Notice() == "" && File.ReadAllBytes(path).SequenceEqual(original),
            "Undo and save restores exact bytes and clears the size warning");
        RejectPaste();
        await File.WriteAllTextAsync(path, "externally modified");
        Call(text, "SelectAll");
        Set(text, "SelectedText", "local changes");
        Check(Dirty() && Notice() == "", "An accepted edit clears the new size warning");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(Dirty() && File.ReadAllText(path) == "externally modified" && Content() == "local changes",
            "Native edits survive a save conflict");
        var conflict = Notice();
        Call(text, "Undo");
        await Until(() => !Dirty(), "Undo conflict edits");
        RejectPaste();
        Check(conflict.Length > 0 && Notice().EndsWith(conflict, StringComparison.Ordinal),
            "Size warning preserves a pending conflict");
        Set(text, "SelectedText", "x");
        Check(Dirty() && Notice() == conflict, "Clearing the size warning retains the conflict alone");
        Call(text, "Undo");
        await Until(() => !Dirty(), "Undo the accepted edit");
        await InvokeAsync(editor, "ChangeAsync", true);
        Check(Content() == "externally modified" && !Dirty() && !(bool)Get(text, "CanUndo"),
            "Reload resets native history");
        await File.WriteAllTextAsync(path, new string('x', 1048576));
        await InvokeAsync(editor, "ChangeAsync", true);
        Check((bool)Get(Field(editor, "_file"), "IsReadOnly") && Field(editor, "_plain") is null &&
            Get(Named(editor, "SaveButton"), "Visibility").ToString() == "Collapsed",
            "Source growing to the read-only threshold switches to the viewer");
        Check(Content().Length == 0 && !(bool)Get(text, "CanUndo"), "Detached editor retains no buffer or undo history");
        await InvokeAsync(host, "CloseTabAsync", editor);
        Call(host, "Select", tab);
    }
}

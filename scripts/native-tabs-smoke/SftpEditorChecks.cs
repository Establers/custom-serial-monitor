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
        const string doc = "Monaco.editor.getEditors()[0]";
        async Task Replace(string text) => await Script("((v) => v.executeEdits('test',[{range:v.getModel().getFullModelRange(),text:" +
            JsonSerializer.Serialize(text) + "}]))(" + doc + ")");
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
        Check(JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) == source &&
            !Dirty() && !(bool)Get(Control("SaveButton"), "IsEnabled"), "Loaded the exact remote text without edits");
        var pathLabel = Control("RemoteFile");
        var pathFlyout = Get(pathLabel, "ContextFlyout");
        Call(pathLabel, "SelectAll");
        Call(pathFlyout, "ShowAt", pathLabel);
        var pathMenu = await WaitForMenuAsync(pathLabel, "Selectable label menu opened");
        CheckMenuRows(pathMenu, "Read-only label");
        Check((bool)Get(ActionNamed(pathMenu, "copy")!, "IsEnabled") && !HasAction(pathMenu, "paste") &&
            !HasAction(pathMenu, "cut"), "A label only offers non-modifying commands");
        Call(pathFlyout, "Hide");
        await Until(() => OpenMenu(pathLabel) is null, "Path menu closed");
        var view = Control("Editor");
        await Script(doc + ".setSelection(new Monaco.Selection(2,4,2,10))");
        var menu = await WebMenuAsync(view, 115, 40);
        CheckMenuRows(menu, "Monaco");
        Check(HasAction(menu, "changeAll") && HasAction(menu, "cut") && HasAction(menu, "paste") &&
            HasAction(menu, "compare") && HasAction(menu, "compareRemote") && !HasAction(menu, "format") &&
            (string)Get(ActionNamed(menu, "copy")!, "KeyboardAcceleratorTextOverride") == "Ctrl+C" &&
            await Script(doc + ".getSelection().toString()") == "\"[2,4 -> 2,10]\"",
            "Editor menu keeps the selected word, Monaco commands and shortcut hints");
        await CaptureElementAsync(menu, "editor-menu-items.png");
        InvokeMenuAction(menu, "selectAll");
        await Until(() => OpenMenu(view) is null, "Editor menu closed");
        await Task.Delay(180);
        Check(await Script(doc + ".getSelection().equalsRange(" + doc + ".getModel().getFullModelRange())") == "true",
            "Select all acts on the Monaco model");
        var wrapMenu = await WebMenuAsync(view, 115, 40);
        var wrapItem = ActionNamed(wrapMenu, "wordWrap")!;
        Check(!(bool)Get(wrapItem, "IsChecked") && (string)Get(wrapItem, "KeyboardAcceleratorTextOverride") == "Alt+Z",
            "Word wrap starts unchecked with the VS Code shortcut");
        InvokeMenuAction(wrapMenu, "wordWrap");
        await Until(() => OpenMenu(view) is null, "Wrap menu closed");
        await Task.Delay(180);
        Check(await Script(doc + ".getLayoutInfo().isViewportWrapping") == "true" && !Dirty(),
            "Word wrap changes only the view");
        var commandsMenu = await WebMenuAsync(view, 115, 40);
        Check((bool)Get(ActionNamed(commandsMenu, "wordWrap")!, "IsChecked") &&
            (string)Get(ActionNamed(commandsMenu, "commands")!, "KeyboardAcceleratorTextOverride") == "Ctrl+Shift+P",
            "The menu reflects the active tab and advertises the command palette");
        await CaptureElementAsync(commandsMenu, "editor-wrap-menu.png");
        InvokeMenuAction(commandsMenu, "commands");
        await Until(() => OpenMenu(view) is null, "Commands menu closed");
        await Task.Delay(350);
        Check(await Script("!!document.activeElement.closest('.quick-input-widget')") == "true",
            "Command palette takes focus in WebView2");
        await Script(doc + ".trigger('test','quickInput.hide')");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'z',altKey:true}))");
        Check(await Script(doc + ".getLayoutInfo().isViewportWrapping") == "false" && !Dirty(), "Alt+Z turns off wrapping");
        // Observe the real command without changing the user's system clipboard.
        await Script("""
            window.clipboardCheck = null;
            window.originalExec = document.execCommand;
            document.execCommand = command => {
                clipboardCheck = [command, document.hasFocus(), document.queryCommandEnabled(command)];
                return true;
            };
            """);
        try
        {
            var copyMenu = await WebMenuAsync(view, 115, 40);
            InvokeMenuAction(copyMenu, "copy");
            await Until(() => OpenMenu(view) is null, "Copy menu closed");
            for (var attempt = 0; attempt < 20 && await Script("clipboardCheck") == "null"; attempt++) await Task.Delay(50);
            Check(await Script("clipboardCheck") == "[\"copy\",true,true]", "Monaco copies only after WebView2 regains focus");
        }
        finally { await Script("document.execCommand=window.originalExec"); }
        // Exercise a real WebView2 shared buffer without touching the system clipboard.
        async Task<long> PasteRequestAsync() => long.Parse(await Script("""
            (() => {
                const v = Monaco.editor.getEditors()[0], bridge = chrome.webview;
                v.focus();
                v.setSelection(new Monaco.Selection(2,4,2,10));
                const post = bridge.postMessage;
                let request;
                try {
                    bridge.postMessage = msg => { if (msg.type === 'contextMenuRequested') request = msg.request; };
                    v.trigger('test','editor.action.showContextMenu');
                } finally { bridge.postMessage = post; }
                return request;
            })()
            """));
        var pasteSample = "\uFEFF한글🙂\r\n" + new string('한', 32768);
        Task PasteAsync(long request) => InvokeAsync(Get(editor, "Surface"), "PasteAsync",
            Get(editor, "DocumentId"), request, pasteSample, (Func<bool>)(() => true));
        // Move the paste target outside the WebView, including a quick return
        // before the clipboard read completes. Never write to the OS clipboard.
        var stalePaste = await PasteRequestAsync();
        FocusGroupControl(Control("ReloadButton"));
        Call(editor, "FocusDocument");
        await PasteAsync(stalePaste);
        await Task.Delay(150);
        Check(!Dirty() && JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) == source,
            "Returning from a toolbar button does not revive an old paste");
        await PasteAsync(await PasteRequestAsync());
        await Until(Dirty, "Shared paste reached the editor");
        Check(JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) ==
            source.Replace("\"device\"", "\"" + pasteSample.ReplaceLineEndings("\n") + "\""), "Shared paste preserves the exact selection and Unicode");
        await Script(doc + ".trigger('test','undo')");
        await Until(() => !Dirty(), "One undo restores the file after a shared paste");
        await Script(doc + ".trigger('test','actions.find')");
        await Task.Delay(300);
        var findPoint = JsonSerializer.Deserialize<double[]>(await Script("""
            (() => {
                const field = document.querySelector('.find-widget textarea');
                field.focus();
                field.value = 'device';
                field.setSelectionRange(0,0);
                const rect = field.getBoundingClientRect();
                return [rect.left + 5, rect.top + 6];
            })()
            """))!;
        var findMenu = await WebMenuAsync(view, findPoint[0], findPoint[1]);
        CheckMenuRows(findMenu, "Monaco find");
        Check(!HasAction(findMenu, "changeAll") && HasAction(findMenu, "paste") &&
            (bool)Get(ActionNamed(findMenu, "selectAll")!, "IsEnabled"), "Find field uses browser text commands");
        InvokeMenuAction(findMenu, "selectAll");
        await Until(() => OpenMenu(view) is null, "Find menu closed");
        await Task.Delay(180);
        Check(await Script("document.activeElement.selectionEnd === 6") == "true" && !Dirty(),
            "Find action selects the query without editing the file");
        await Script(doc + ".trigger('test','closeFindWidget');" + doc + ".focus()");
        await Replace("Abcdefg\nABCDEFGHIJKLMNOPQRSTUVWXYZ\n한글 입력과 기호 !@#\nAbcdefg 한글 Abcdefg");
        await Script(doc + ".focus();" + doc + ".setPosition({lineNumber:1,column:8});" + doc + ".updateOptions({cursorBlinking:'solid'})");
        await CaptureEditor("sftp-editor-caret");
        Check(await Script("""
            (() => {
                const range = document.createRange();
                range.selectNodeContents(document.querySelector('.view-line'));
                const caret = document.querySelector('.cursors-layer .cursor');
                return Math.abs(caret.getBoundingClientRect().left - range.getBoundingClientRect().right) <= 2;
            })()
            """) == "true", "Caret aligns with the end of the rendered English text");
        await Script("document.querySelector('#larger').click()");
        Check(await Script(doc + ".getRawOptions().fontSize") == "14", "Monaco font size increases");
        await Script("document.querySelector('#font-size').click()");
        Check(await Script(doc + ".getRawOptions().fontSize") == "13", "Monaco font size resets");
        await Replace(source);
        await Until(() => !Dirty(), "Restored original");
        // Drop one load acknowledgement and send the preceding generation.
        // The fallback must identify the new model without reloading its text.
        await Script("""
            window.beforeAck = chrome.webview.postMessage.bind(chrome.webview);
            window.heldAck = null;
            chrome.webview.postMessage = m => {
                if (m.type !== 'loaded') return beforeAck(m);
                heldAck = m;
                beforeAck({...m,load:m.load-1});
            };
            """);
        try
        {
            var pendingReload = InvokeAsync(editor, "ChangeAsync", true);
            for (var i = 0; i < 100 && await Script("!!heldAck") != "true"; i++) await Task.Delay(25);
            Check(await Script("!!heldAck") == "true" && !(bool)Field(editor, "_ready"), "Stale load acknowledgement ignored");
            await Replace("draft while awaiting acknowledgement");
            await pendingReload.WaitAsync(TimeSpan.FromSeconds(8));
            Check(Dirty() && (bool)Get(Control("SaveButton"), "IsEnabled") &&
                await Script(doc + ".getValue()") == "\"draft while awaiting acknowledgement\"",
                "Missing load acknowledgement recovers without replacing the draft");
        }
        finally { await Script("chrome.webview.postMessage=beforeAck"); }
        await Replace(source);
        await Until(() => !Dirty(), "Restored text after missing load acknowledgement");
        var mixed = source.Insert(source.IndexOf('\n'), "\r");
        await File.WriteAllTextAsync(path, mixed);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => (bool)Field(editor, "_ready") && (string)Get(Control("Notice"), "Text") == "",
            "Mixed LF and CRLF reload without a format error");
        Check(await Script("document.querySelector('#eol').value") == "\"LF\"" &&
            JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) == source && !Dirty() &&
            File.ReadAllText(path) == mixed, "The editor chooses LF without changing the mixed file on disk");
        await CaptureEditor("mixed-reload");
        var normalized = source.Replace("1000", "1200");
        await Replace(normalized);
        await Until(Dirty, "Edited a value in a mixed file");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllText(path) == normalized, "First edited save normalizes every line to LF");
        await Script("const picker=document.querySelector('#eol'); picker.value='CRLF'; picker.dispatchEvent(new Event('change'))");
        await Until(Dirty, "Changing only EOL enables saving");
        await CaptureEditor("selected-crlf");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllText(path) == normalized.ReplaceLineEndings("\r\n"),
            "EOL-only change converts the entire file to CRLF");
        await Script(doc + ".trigger('keyboard','undo')");
        await Until(Dirty, "Undo EOL conversion across a save");
        Check(await Script("document.querySelector('#eol').value") == "\"LF\"", "EOL selector follows undo");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllText(path) == normalized, "Undo and save restores LF");

        const int maxBytes = 8 * 1024 * 1024;
        var full = source.PadRight(maxBytes - (System.Text.Encoding.UTF8.GetByteCount(source) - source.Length));
        await File.WriteAllTextAsync(path, full);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => Get(Control("SaveButton"), "Visibility").ToString() == "Collapsed" &&
            !Busy() && (bool)Field(editor, "_ready"),
            "Reload makes a file at the size limit read-only");
        await CaptureEditor("sftp-read-only");
        Check((bool)Get(Control("ReloadButton"), "IsEnabled") && await Script(doc + ".getRawOptions().readOnly") == "true" &&
            await Script("document.querySelector('#eol').disabled") == "true",
            "Read-only mode leaves reload available");
        var readMenu = await WebMenuAsync(view, 115, 40);
        Check(HasAction(readMenu, "copy") && HasAction(readMenu, "selectAll") &&
            HasAction(readMenu, "wordWrap") && HasAction(readMenu, "commands") &&
            !HasAction(readMenu, "compare") && !HasAction(readMenu, "compareRemote") && !HasAction(readMenu, "format") &&
            !HasAction(readMenu, "cut") && !HasAction(readMenu, "paste") && !HasAction(readMenu, "changeAll"),
            "Read-only editor offers no modifying commands");
        Call(editor, "CloseEditMenu");
        await Until(() => OpenMenu(view) is null, "Read-only menu dismissed");
        await Replace("attempted edit");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && !Busy() && (string)Get(Control("Notice"), "Text") == "" &&
            await Script(doc + ".getModel().getValueLength()") == ((string)Get(Field(editor, "_file"), "Text")).Length.ToString() &&
            (long)Get(Field(editor, "_file"), "PageCount") == 4 && File.ReadAllText(path) == full,
            "Read-only input and save leave both copies unchanged without a warning");
        await File.WriteAllTextAsync(path, source);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => Get(Control("SaveButton"), "Visibility").ToString() == "Visible" &&
            !Busy() && (bool)Field(editor, "_ready"),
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
        Check(await Script("remoteEditor.lines()[0]") == "4" && Dirty(), "Ctrl+G moved Monaco without losing edits");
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
        Check(Dirty() && JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) == edited,
            "Opening source folder preserves local edits");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await CaptureEditor("sftp-editor-light");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'f',ctrlKey:true}))");
        await Task.Delay(250);
        const string find = "document.querySelector('.find-widget .find-part textarea, .find-widget .find-part input')";
        Check(await Script("!!" + find) == "true", "Ctrl+F opens file search");
        await Script(find + ".value='sensor'; " + find + ".dispatchEvent(new Event('input'))");
        await CaptureEditor("sftp-editor-find");
        await Script(doc + ".trigger('keyboard','closeFindWidget')");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await Until(() => !Busy() && !Dirty(), "Ctrl+S saves through SFTP");
        Check(File.ReadAllText(path) == edited && folder.GetFiles().Length == 1, "Save does not leave extra files");
        await Script(doc + ".trigger('keyboard','undo')");
        await Until(Dirty, "Ctrl+Z works after saving");
        Check(JsonSerializer.Deserialize<string>(await Script(doc + ".getValue()")) == source &&
            File.ReadAllText(path) == edited, "Undo changes only the open document");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'s',ctrlKey:true}))");
        await Until(() => !Busy() && !Dirty(), "Save after undo");
        Check(File.ReadAllText(path) == source && folder.GetFiles().Length == 1, "Undo and save restored the remote original");
        await Replace("local edits");
        await Until(Dirty, "Edit again");
        // Simulate the temporary disappearance of a file during another
        // writer's rename. Never change the baseline on a comparison.
        File.Move(path, path + ".away");
        await InvokeAsync(editor, "CheckDeviceAsync");
        await InvokeAsync(editor, "CompareDeviceAsync");
        Check((bool)Field(editor, "_remoteChanged") && !Busy() && Dirty() &&
            await Script(doc + ".getValue()") == "\"local edits\"" &&
            await Script("document.querySelector('#comparison').hidden") == "true",
            "Missing device file keeps the editor available and the local draft intact");
        File.Move(path + ".away", path);
        await InvokeAsync(editor, "CompareDeviceAsync");
        await Script("document.querySelector('#close-diff').click()");
        Check(!(bool)Field(editor, "_remoteChanged") && Dirty() && (string)Get(Control("Notice"), "Text") == "",
            "Explicit comparison with the restored original clears a stale warning");
        File.WriteAllText(path, "other writer");
        Check((bool)Get(Field(editor, "_watch"), "IsRunning"), "Active editor watches the device file");
        await InvokeAsync(editor, "CheckDeviceAsync");
        await Until(() => Get(Control("CompareDevice"), "Visibility").ToString() == "Visible",
            "External change offers a comparison before saving");
        Check(Dirty() && await Script(doc + ".getValue()") == "\"local edits\"" && !(bool)Get(Field(editor, "_watch"), "IsRunning"),
            "Metadata change stops polling and preserves the draft");
        Press(Control("CompareDevice"));
        await Until(() => !Busy(), "Read device version");
        await Task.Delay(300);
        Check(await Script("!document.querySelector('#comparison').hidden && !document.querySelector('#diff .sftp-revert')") == "true" &&
            await Script("Monaco.editor.getModels().some(m => m.getValue() === 'other writer')") == "true",
            "Device comparison is read-only and uses the new bytes");
        await CaptureEditor("sftp-compare-device");
        await Script("document.querySelector('#close-diff').click()");
        Check(await Script(doc + ".getValue()") == "\"local edits\"" && File.ReadAllText(path) == "other writer",
            "Closing the comparison changes neither side");
        Press(Control("SaveButton"));
        await Until(() => !Busy() && Get(Control("Notice"), "Text").ToString() is { Length: > 0 },
            "Conflicting remote edit reported");
        Check(Dirty() && File.ReadAllText(path) == "other writer", "Conflicting changes are never overwritten");
        var conflictNotice = (string)Get(Control("Notice"), "Text");
        await CaptureElementAsync(Control("Notice"), "sftp-editor-conflict.png");
        var limit = $"{maxBytes / (1024 * 1024)} MiB";
        await Script(doc + ".pushUndoStop()");
        var chars = maxBytes / 3 + 1;
        await Script("((v) => v.executeEdits('test',[{range:v.getModel().getFullModelRange(),text:'한'.repeat(" +
            chars + ")}]))(" + doc + ")");
        await Until(() => ((string)Get(Control("Notice"), "Text")).Contains(limit), "Warn about oversized UTF-8 input");
        await Task.Delay(150);
        await CaptureElementAsync(Control("Notice"), "sftp-editor-limit.png");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(await Script(doc + ".getModel().getValueLength()") == chars.ToString() && Dirty() &&
            !(bool)Get(Control("SaveButton"), "IsEnabled") && File.ReadAllText(path) == "other writer" &&
            ((string)Get(Control("Notice"), "Text")).Contains(conflictNotice), "Keep oversized edits and conflict without saving");
        await Script(doc + ".trigger('keyboard','undo')");
        await Until(() => (string)Get(Control("Notice"), "Text") == conflictNotice &&
            (bool)Get(Control("SaveButton"), "IsEnabled"), "Undo clears only the size warning and enables saving");
        Check(await Script(doc + ".getValue()") == "\"local edits\"", "Undo restores the previous edit");
        await Script(doc + ".trigger('keyboard','redo')");
        await Until(() => ((string)Get(Control("Notice"), "Text")).Contains(limit), "Redo restores the oversized draft");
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
        await Until(() => !Busy() && !Dirty() && (bool)Field(editor, "_ready"), "Reload replaces the local snapshot");
        await Task.Delay(200);
        Check(await Script(doc + ".getValue()") == "\"other writer\"", "Reload reads the latest version");
        var savedStatus = (string)Get(Control("StateLabel"), "Text");
        Call(host, "Select", tab);
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "z-peer.txt"), "independent");
        await InvokeAsync(browser, "Navigate", "/config", false);
        var peerEntry = ((Array)Get(files, "ItemsSource")).Cast<object>().Select(row => Get(row, "Entry"))
            .Single(file => (string)Get(file, "Name") == "z-peer.txt");
        await InvokeAsync(browser, "OpenItemAsync", peerEntry);
        var peer = Field(host, "_active");
        await Until(() => (bool)Field(peer, "_ready"), "Peer opened before the delayed save");
        Call(host, "Select", editor);
        await Until(() => (bool)Field(editor, "_ready"), "Source ready before the delayed save");
        File.WriteAllText(Path.Combine(root, "hold-on-save"), "");
        await Replace("confirmed after cancel");
        await Until(Dirty, "Edit before late cancellation");
        Press(Control("SaveButton"));
        await Until(() => File.Exists(Path.Combine(root, "editor-ui")), "Server replaced the file before answering");
        Press(Control("CancelOperation"));
        await Until(() => Busy() && (bool)Get(Field(editor, "_operation"), "IsCancellationRequested"),
            "Cancel while waiting for the rename reply");
        Call(host, "Select", peer);
        await Until(() => (bool)Field(peer, "_ready"), "Peer remains available while the save is locked");
        var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        Call(host, "MoveTab", editor, peer, Enum.Parse(drop, "Right"), -1);
        File.WriteAllText(Path.Combine(root, "editor-ui.release"), "");
        await Until(() => !Busy() && !Dirty(), "Late cancellation still confirms the remote save");
        await Until(() => Get(peer, "Surface") != Get(editor, "Surface") &&
            Get(Get(editor, "Surface"), "Current") == editor && (bool)Field(editor, "_ready"),
            "Split finishes after a delayed save without exporting the locked model");
        Check(await Script(doc + ".getValue()") == "\"confirmed after cancel\"" && !(bool)Get(peer, "Dirty"),
            "Late save acknowledgement belongs only to its original file");
        await InvokeAsync(host, "CloseTabAsync", peer);
        Call(host, "Select", editor);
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
            await Script(doc + ".getValue()") == "\"new content\"",
            "Unconfirmed save keeps edits and differs from a pre-save conflict");
        var discard = InvokeAsync(host, "CloseTabAsync", editor);
        await Until(() => (bool)Get(editor, "HasDialog"), "Unconfirmed save still prompts before close");
        await Task.Delay(400);
        Confirm(Dialog(serial));
        await discard;
        Call(host, "Select", tab);
        await CheckPlainDocumentAsync(tab, browser, files, folder, host, serial, maxBytes);
        await InvokeAsync(browser, "Navigate", "/", false);
        folder.MoveTo(Path.Combine(root, "sample-config"));
        await InvokeAsync(browser, "Navigate", "/", false);
    }

    private static async Task CheckPlainDocumentAsync(object tab, object browser, object files,
        DirectoryInfo folder, object host, object serial, int maxBytes)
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
        Check(await Script("document.querySelector('button#language').textContent === 'C' && Monaco.editor.getEditors()[0].getModel().getLanguageId() === 'c'") == "true",
            "A C extension selects the source language");
        await Task.Delay(250);
        var colors = await Script("new Set([...document.querySelectorAll('.view-line span[class*=mtk]')].map(el => getComputedStyle(el).color)).size");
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
        var openEncoding = Named(actions, "SftpOpenEncoding");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), openEncoding)!, "Invoke");
        await Until(() => (bool)Get(tab, "HasDialog"), "File menu offers manual decoding before opening");
        await Task.Delay(350);
        var openDialog = Dialog(serial);
        Set(Named(openDialog, "SftpEncodingChoice"), "SelectedItem", "UTF-8");
        Confirm(openDialog);
        await Until(() => Field(host, "_active") != tab, "Opened with explicit UTF-8");
        var manual = Field(host, "_active");
        await Until(() => (bool)Field(manual, "_ready"), "Manually decoded document ready");
        Check((bool)Get(Field(manual, "_file"), "Bom") && File.ReadAllBytes(path).SequenceEqual(original),
            "Open with encoding recognizes the original UTF-8 BOM");
        await InvokeAsync(host, "CloseTabAsync", manual);
        Call(host, "Select", tab);
        await Until(() => Call(files, "ContainerFromIndex", 0) is not null, "C file row visible after manual open");
        FocusGroupControl(Call(files, "ContainerFromIndex", 0)!);
        PostSetupKey(0x5d, 0x5d);
        actions = await WaitForMenuAsync(files, "Opened menu for plain text");
        var openPlain = Named(actions, "SftpPlain");
        Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), openPlain)!, "Invoke");
        await Until(() => Field(host, "_active") != tab, "Plain text action opens a new editor");
        var editor = Field(host, "_active");
        await Until(() => (bool)Field(editor, "_ready"), "Monaco plain text ready");
        core = Get(Named(editor, "Editor"), "CoreWebView2");
        const string view = "Monaco.editor.getEditors()[0]";
        async Task<string?> Content() => JsonSerializer.Deserialize<string>(
            await Script(view + ".getModel().getValue(Monaco.editor.EndOfLinePreference.LF)"));
        bool Dirty() => (bool)Get(editor, "Dirty");
        var lf = code.ReplaceLineEndings("\n");
        Check(await Script(view + ".getModel().getLanguageId()") == "\"plaintext\"" &&
            await Content() == lf && !Dirty(), "Plain text mode uses the same editor and keeps tabs and CRLF");
        await Script("document.querySelector('#cursor').click()");
        await GoToEditorLineAsync(serial, editor, 4, false);
        Check(await Script("remoteEditor.lines()[0]") == "4" && !Dirty(), "Clicking the cursor indicator goes to a line");

        // All files on one connection share a browser until both panes are visible.
        var sample = Path.Combine(folder.FullName, "sample.py");
        await File.WriteAllTextAsync(sample, "ab\r\ncd\r\nef\r\n");
        Call(host, "Select", tab);
        await InvokeAsync(browser, "Navigate", "/config", false);
        var python = ((Array)Get(files,"ItemsSource")).Cast<object>().Select(row => Get(row,"Entry"))
            .Single(file => (string)Get(file,"Name") == "sample.py");
        var shared = Get(editor, "Surface");
        await Script("window.firstModel = Monaco.editor.getEditors()[0].getModel(); true");
        await InvokeAsync(browser, "OpenItemAsync", python);
        var other = Field(host, "_active");
        await Until(() => (bool)Field(other, "_ready"), "Second file loaded");
        Check(Get(editor, "Surface") == shared && Get(other, "Surface") == shared &&
            await Content() == "ab\ncd\nef\n" && await Script(view + ".getModel().getLanguageId()") == "\"python\"",
            "Unedited documents reuse a single Monaco editor");
        await Script(view + ".trigger('keyboard','type',{text:'x'})");
        await Until(() => (bool)Get(other, "Dirty"), "Second tab retains an unsaved edit");
        Call(host, "Select", editor);
        await Until(() => (bool)Field(editor, "_ready"), "Original file restored");
        Check(Get(editor, "Surface") == shared && await Content() == lf && await Script("remoteEditor.lines()[0]") == "4" &&
            await Script(view + ".getModel() === window.firstModel") == "true",
            "Returning restores the same Monaco model and cursor");
        var side = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
        Call(host, "MoveTab", other, editor, Enum.Parse(side, "Right"), -1);
        await Until(() => (bool)Field(other, "_ready"), "Split file ready");
        core = Get(Named(editor, "Editor"), "CoreWebView2");
        Check(Get(other, "Surface") == shared && Get(editor, "Surface") != shared && await Content() == lf &&
            await Script("Monaco.editor.getModels().length") == "1",
            "Split moves the pristine view and keeps the edited model in its original browser");
        shared = Get(editor, "Surface");
        var splitCore = Get(Named(other, "Editor"), "CoreWebView2");
        async Task<string> SplitScript(string js) =>
            await (IAsyncOperation<string>)Call(splitCore,"ExecuteScriptAsync",js)!;
        Check((bool)Get(other, "Dirty") && await SplitScript(view + ".getModel().getLineContent(1).startsWith('x')") == "true",
            "Split preserves the unsaved draft in the other pane");
        await SplitScript(view + ".trigger('keyboard','undo')");
        await Until(() => !(bool)Get(other, "Dirty"), "Undo restores original source in the split pane");
        await InvokeAsync(host, "CloseTabAsync", other);
        Call(host, "Select", editor);

        var timer = System.Diagnostics.Stopwatch.StartNew();
        await Script(view + ".setSelection(" + view + ".getModel().getFullModelRange());" +
            view + ".trigger('keyboard','paste',{text:'int sensor = 123;\\n'.repeat(24000),pasteOnNewLine:false})");
        var insertMs = timer.ElapsedMilliseconds;
        await Until(Dirty, "Large paste received");
        var expected = string.Concat(Enumerable.Repeat("int sensor = 123;\n", 24000));
        var tickMs = timer.ElapsedMilliseconds;
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, "bulk-edit.json"),
            JsonSerializer.Serialize(new { lines = 24000, chars = expected.Length, insertMs, tickMs }));
        Check(await Content() == expected && await Script("document.querySelectorAll('.view-line').length < 500") == "true",
            "Bulk paste replaces all rows and layout remains bounded");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(
            System.Text.Encoding.UTF8.GetBytes("\uFEFF" + expected.ReplaceLineEndings("\r\n"))),
            "Save preserves the BOM, CRLF, and final empty line");
        Call(host, "Select", tab);
        await InvokeAsync(browser, "OpenItemAsync", python);
        var reopened = Field(host, "_active");
        await Until(() => (bool)Field(reopened, "_ready"), "Reopened second file ready");
        Check(Get(editor, "Surface") == shared && Get(reopened, "Surface") == shared,
            "Saving a document keeps the original model for undo");
        await Script("((p)=>{p.value='LF'; p.dispatchEvent(new Event('change'));})(document.querySelector('#eol'))");
        await Script(view + ".setSelection(" + view + ".getModel().getFullModelRange());" +
            view + ".trigger('keyboard','paste',{text:'z',pasteOnNewLine:false})");
        await Until(() => (bool)Get(reopened, "Dirty"), "Reopened file edited");
        Call(host, "Select", editor);
        await Until(() => (bool)Field(editor, "_ready"), "Showing the saved editor");
        Call(host, "MoveTab", reopened, editor, Enum.Parse(side, "Right"), -1);
        await Until(() => (bool)Field(reopened, "_ready"), "Split two previously edited documents");
        splitCore = Get(Named(reopened, "Editor"), "CoreWebView2");
        Check(Get(reopened, "Surface") != shared && (bool)Get(reopened, "Dirty") &&
            await SplitScript(view + ".getValue().startsWith('z')") == "true" && await Content() == expected,
            "Split preserves the transferred draft and the other editor's saved state");
        Call(host, "Select", reopened);
        await InvokeAsync(reopened, "ChangeAsync", false);
        Check(!(bool)Get(reopened, "Dirty") && File.ReadAllText(sample) == "z", "Transferred draft saved");
        await SplitScript(view + ".trigger('keyboard','undo')");
        await SplitScript(view + ".trigger('keyboard','undo')");
        await Until(() => (bool)Get(reopened, "Dirty"), "Undo transferred text and EOL");
        Check(JsonSerializer.Deserialize<string>(await SplitScript(view + ".getValue()")) == "ab\r\ncd\r\nef\r\n",
            "Both undo steps recover the original CRLF document");
        await SplitScript(view + ".trigger('keyboard','redo')");
        await SplitScript(view + ".trigger('keyboard','redo')");
        await Until(() => !(bool)Get(reopened, "Dirty"), "Redo returns to the saved version");
        Check(await SplitScript(view + ".getValue()") == "\"z\"", "No stale suffix after CRLF to LF redo");
        await SplitScript(view + ".setPosition({lineNumber:1,column:2});" + view + ".trigger('keyboard','type',{text:'!'})");
        await Until(() => (bool)Get(reopened, "Dirty"), "Edit after redo");
        await InvokeAsync(reopened, "ChangeAsync", false);
        Check(File.ReadAllText(sample) == "z!", "Post-redo save has exactly the visible text");
        await InvokeAsync(host, "CloseTabAsync", reopened);
        Call(host, "Select", editor);
        await Until(() => (bool)Field(editor, "_ready"), "Saved model reactivated after neighbor closed");
        await Script(view + ".trigger('keyboard','undo')");
        await Until(Dirty, "Undo crosses the save boundary");
        Check(await Content() == lf, "Undo restored the original text");
        await Script(view + ".trigger('keyboard','redo')");
        await Until(() => !Dirty(), "Redo restored the saved state");
        Check(await Content() == expected, "Redo restored all rows");
        foreach (var singleLine in new[] { "", "\uFEFF한글" })
        {
            await File.WriteAllBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(singleLine));
            await InvokeAsync(editor, "ChangeAsync", true);
            await Until(() => (bool)Field(editor, "_ready"), "Loaded file without a line ending");
            await Script(view + ".setPosition(" + view + ".getModel().getFullModelRange().getEndPosition());" +
                view + ".trigger('keyboard','type',{text:'\\n'});" + view + ".trigger('keyboard','type',{text:'b'})");
            await Until(Dirty, "First newline modified the document");
            await InvokeAsync(editor, "ChangeAsync", false);
            Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(singleLine + "\nb")),
                "First newline saves as LF and preserves the original BOM");
        }
        var cp949 = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        var korean = cp949.GetBytes("테스트\r\n장비");
        await File.WriteAllBytesAsync(path, korean);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => (bool)Field(editor, "_ready"), "CP949 file ready");
        Check(await Content() == "테스트\n장비" &&
            await Script("document.querySelector('#format').textContent.includes('CP949')") == "true",
            "Shows the Korean encoding and normalized line endings");
        await Script(view + ".trigger('keyboard','type',{text:'😀'})");
        await Until(Dirty, "Added a character outside CP949");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(Dirty() && (await Content())!.Contains("😀") && File.ReadAllBytes(path).SequenceEqual(korean) &&
            ((string)Get(Named(editor, "Notice"), "Text")).Contains("CP949"),
            "An unencodable character keeps the draft and leaves the original bytes intact");
        await Script(view + ".trigger('keyboard','undo')");
        await Until(() => !Dirty() && (string)Get(Named(editor, "Notice"), "Text") == "", "Undo restores CP949 text and clears warning");
        await Script(view + ".setPosition({lineNumber:2,column:3});" + view + ".trigger('keyboard','type',{text:' 확인'})");
        await Until(Dirty, "Edited a Korean file");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(cp949.GetBytes("테스트\r\n장비 확인")) &&
            (string)Get(Named(editor, "Notice"), "Text") == "", "Saving keeps CP949 and CRLF");
        async Task PickEncoding(bool save, string label, string? capture = null)
        {
            await Script("document.querySelector('#encoding').click()");
            await Until(() => (bool)Get(editor, "HasDialog"), "Encoding picker opened");
            await Task.Delay(350);
            var dialog = Dialog(serial);
            Set(Named(dialog, save ? "SftpEncodingSave" : "SftpEncodingReopen"), "IsChecked", true);
            var selector = Named(dialog, "SftpEncodingChoice");
            Set(selector, "SelectedItem", label);
            Check((string)Get(selector, "SelectedItem") == label, "Selected " + label);
            if (capture is not null)
            {
                await Task.Delay(250);
                await CaptureElementAsync(Named(dialog, "BackgroundElement"), capture);
            }
            Confirm(dialog);
            if (!save && Dirty())
            {
                // The discard confirmation can replace the picker between polls.
                await Task.Delay(500);
                Check((bool)Get(editor, "HasDialog") && !ReferenceEquals(Dialog(serial), dialog),
                    "Discard confirmation replaces the encoding picker");
            }
            else await Until(() => !(bool)Get(editor, "HasDialog"), "Encoding picker closed");
        }
        var ambiguous = Convert.FromHexString("C2A30D0A");
        await File.WriteAllBytesAsync(path, ambiguous);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => (bool)Field(editor, "_ready"), "Reopened ambiguous encoding");
        Check(await Content() == "£\n", "Automatic mode favors UTF-8");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        await PickEncoding(false, "EUC-KR (CP949)", "encoding-reopen.png");
        await Until(() => (bool)Field(editor, "_ready") && (int)Get(Field(editor, "_file"), "CodePage") == 949,
            "Reopened with CP949");
        Check(!Dirty() && await Content() == "짙\n" && File.ReadAllBytes(path).SequenceEqual(ambiguous),
            "Manual decoding never rewrites remote bytes");
        Set(editor, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Light"));
        await PickEncoding(true, "UTF-8 BOM", "encoding-save.png");
        await Until(() => !(bool)Get(editor, "Busy") && (bool)Get(Field(editor, "_file"), "Bom"),
            "Encoding-only save completed");
        Check(File.ReadAllBytes(path).SequenceEqual(System.Text.Encoding.UTF8.GetBytes("\uFEFF짙\r\n")) &&
            await Script("document.querySelector('#encoding').textContent") == "\"UTF-8 BOM\"",
            "Encoding-only save updates the status bar and remote bytes");
        await Script(view + ".trigger('keyboard','type',{text:'x'})");
        await Until(Dirty, "Draft before changing encoding");
        await PickEncoding(false, "UTF-8");
        await Until(() => (bool)Get(editor, "HasDialog"), "Reopen confirms discarding unsaved changes");
        await Task.Delay(350);
        Call(Dialog(serial), "Hide");
        await Until(() => !(bool)Get(editor, "Busy"), "Cancelled encoding change");
        Check(Dirty() && (await Content())!.Contains('x'), "Cancelling keeps all local edits");
        await Script(view + ".trigger('keyboard','undo')");
        await Until(() => !Dirty(), "Undo after cancelled reopen");
        // Start two bytes below the limit, including the original BOM and CRLFs.
        var large = "\uFEFF" + string.Concat(Enumerable.Repeat(new string('x', 126) + "\r\n", maxBytes / 128 - 1)) +
            new string('y', 120) + "한";
        await File.WriteAllTextAsync(path, large);
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => (bool)Field(editor, "_ready"), "Loaded full multi-MiB document");
        await Script(view + ".setPosition(" + view + ".getModel().getFullModelRange().getEndPosition());" +
            view + ".trigger('keyboard','type',{text:'z'})");
        await Until(Dirty, "Edited the last line");
        await InvokeAsync(editor, "ChangeAsync", false);
        Check(!Dirty() && File.ReadAllBytes(path).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(large + "z")),
            "Save one byte below the limit preserves the entire file, BOM and CRLF");
        await File.AppendAllTextAsync(path, "x");
        await InvokeAsync(editor, "ChangeAsync", true);
        await Until(() => (bool)Field(editor, "_ready") && (bool)Get(Field(editor, "_file"), "IsReadOnly"),
            "Reload at the size limit");
        Check(Get(Named(editor, "SaveButton"), "Visibility").ToString() == "Collapsed" &&
            await Script(view + ".getRawOptions().readOnly") == "true", "Plain text stays in Monaco when it becomes read-only");
        await InvokeAsync(host, "CloseTabAsync", editor);
        Call(host, "Select", tab);
    }
}

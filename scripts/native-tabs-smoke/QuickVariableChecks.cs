using System.Collections;
using Windows.Foundation;

public static partial class StartupHook
{
    // Covers the real WinRT WebMessageReceived projection and XAML dialog lifetime.
    // The only TX is to the disposable app's MOCK service.
    private static async Task CheckHexAndQuickCommandsAsync(object window, object model)
    {
        await InvokeAsync(model, "InitializeAsync");
        await Until(() => !(bool)Get(model, "IsBusy"), "Temporary test tab ready");
        Check(!(bool)Get(model, "IsConnected"), "Disconnected initially");
        var assembly = model.GetType().Assembly;
        object Mode(string name, string value) =>
            Enum.Parse(assembly.GetType("SerialMonitor.WinUI.Models." + name)!, value);
        Set(model, "IsTerminalDirectInputEnabled", false);
        Set(model, "SelectedRxDisplayMode", Mode("RxDisplayMode", "Hex"));
        await InvokeAsync(model, "ClearScreenAsync");
        var line = assembly.GetType("SerialMonitor.WinUI.Models.LogLine")!;
        var rx = line.GetMethod("Rx")!;
        var args = rx.GetParameters().Select(p => p.DefaultValue).ToArray();
        args[0] = "";
        args[1] = Convert.FromHexString("AA5503FF007E");
        var lines = Array.CreateInstance(line, 1);
        lines.SetValue(rx.Invoke(null, args), 0);
        Call(model, "ApplyLogRenderBatch", lines);
        var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
        async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(core, "ExecuteScriptAsync", js)!;
        for (var i = 0; i < 100; i++)
        {
            if (await Script("hexSelectionHintEnabled && terminal.buffer.active.getLine(0)?.translateToString(true).includes('FF 00')") == "true")
                break;
            await Task.Delay(50);
        }
        Check(await Script("""
            (() => {
                const x = terminal.buffer.active.getLine(0).translateToString(true).indexOf('FF 00');
                if (x < 0) return false;
                pointerSelectionGesture = true;
                terminal.select(x, 0, 5);
                document.dispatchEvent(new PointerEvent('pointerup', {button:0, clientX:200, clientY:50}));
                return true;
            })()
            """) == "true", "Select a real HEX row");
        var text = "";
        for (var i = 0; i < 60; i++)
        {
            text = await Script(@"hexSelectionHint.innerText.replace(/\s+/g, ' ').trim()");
            if (text.Contains("(-256)")) break;
            await Task.Delay(50);
        }
        Check(text == "\"2 B LE 255 BE 65280 (-256)\"", "WinUI approved both byte orders: " + text);
        Check(await Script("hexSelectionHint.offsetHeight <= 40 && getComputedStyle(hexSelectionHint).fontWeight === '400'") == "true",
            "HEX readout stays compact and regular");
        Check(await Script("""
            (() => {
                document.dispatchEvent(new KeyboardEvent('keydown', {key:'Shift', shiftKey:true, bubbles:true}));
                const binary = hexSelectionHint.textContent.includes('11111111 00000000');
                document.dispatchEvent(new KeyboardEvent('keyup', {key:'Shift', bubbles:true}));
                return binary && !hexSelectionHint.textContent.includes('11111111') && terminal.getSelection() === 'FF 00';
            })()
            """) == "true", "Shift reveals the bits without changing the selection");

        await ConnectMock(model);
        await Until(() => (bool)Get(model, "CanSendManualTx"), "MOCK ready to send");
        var commandType = assembly.GetType("SerialMonitor.WinUI.Models.TxCommand")!;
        var sent = Convert.ToInt64(Get(model, "SentCommandCount"));
        var commands = Get(model, "Commands");
        var history = ((IList)Get(commands, "CommandHistory")).Count;
        foreach (var hex in new[] { false, true })
        {
            var name = hex ? "상태 확인" : "팬 속도 설정";
            var source = hex ? "AA 55 {ID} 03 {DATA} FF" : "set fan {RPM}";
            var expected = hex ? "AA 55 01 03 00 64 FF" : "set fan 1500";
            var cmd = Activator.CreateInstance(commandType, name, source)!;
            Set(cmd, "UseVariables", true);
            Set(cmd, "TxMode", Mode("TxSendMode", hex ? "Hex" : "Terminal"));
            Set(cmd, "LineEndingMode", Mode("TxLineEndingMode", "Crlf"));
            Set(cmd, "OptionalShortcut", hex ? "Ctrl+2" : "Ctrl+1");
            var editor = InvokeAsync(window, "ShowSavedCommandDialogAsync", "빠른 명령 편집", cmd);
            await Task.Delay(500);
            var dialog = Dialog(window);
            await CaptureElementAsync(Named(dialog, "BackgroundElement"), hex ? "edit-hex.png" : "edit-txt.png");
            Press(Named(dialog, "PrimaryButton"));
            await editor.WaitAsync(TimeSpan.FromSeconds(5));
            var saved = Get(editor, "Result");
            Check((bool)Get(saved, "UseVariables") && (string)Get(saved, "CommandText") == source, "Editor preserves template");
            Check((bool)Call(model, "AddSavedCommand", saved)!, "Saved for MOCK");
            await Task.Delay(200);
            var item = ((IList)Get(commands, "SavedCommands")).Cast<object>().Single(c => (string)Get(c, "Name") == name);
            var button = Tree(Field(window, "QuickCommandPanel")).First(c => c.GetType().Name == "Button" &&
                ReferenceEquals(Get(c, "CommandParameter"), item));
            Press(button);
            await Task.Delay(500);
            var prompt = Dialog(window);
            Check(!(bool)Get(prompt, "IsPrimaryButtonEnabled"), "Empty input cannot send");
            var inputs = Tree(prompt).Where(c => c.GetType().Name == "TextBox").ToArray();
            Check(inputs.Length == (hex ? 3 : 2), "One editor per variable and one preview");
            if (hex)
            {
                Set(inputs[0], "Text", "A");
                Set(inputs[1], "Text", "00 64");
                await Task.Delay(150);
                Check(!(bool)Get(prompt, "IsPrimaryButtonEnabled"), "Odd digits cannot send");
            }
            Set(inputs[0], "Text", hex ? "01" : "1500");
            await Until(() => (bool)Get(prompt, "IsPrimaryButtonEnabled"), "Complete values enable sending");
            Check((string)Get(inputs[^1], "Text") == expected, "Preview matches the command");
            Set(inputs[0], "Text", hex ? "02" : "1501");
            Check(!(bool)Get(prompt, "IsPrimaryButtonEnabled"), "An outdated preview cannot be submitted");
            Set(inputs[0], "Text", hex ? "01" : "1500");
            await Until(() => (bool)Get(prompt, "IsPrimaryButtonEnabled") && (string)Get(inputs[^1], "Text") == expected,
                "Latest value shown before enabling TX");
            await CaptureElementAsync(Named(prompt, "BackgroundElement"), hex ? "variables-hex.png" : "variables-txt.png");
            Press(Named(prompt, "PrimaryButton"));
            sent++;
            await Until(() => Convert.ToInt64(Get(model, "SentCommandCount")) == sent, "Single confirmed TX");
            Check((string)Get(model, "LastSentCommandText") == expected &&
                (int)Get(model, "LastTxByteCount") == (hex ? 7 : 14), "MOCK payload and ending");
            Check((string)Get(item, "CommandText") == source, "Stored command remains unchanged");
            var shortcut = InvokeAsync(model, "SendSavedCommandShortcutAsync", Get(item, "OptionalShortcut"));
            await Task.Delay(500);
            Call(Dialog(window), "Hide");
            await shortcut.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Convert.ToInt64(Get(model, "SentCommandCount")) == sent, "Shortcut cancel never sends");
        }
        Check(((IList)Get(commands, "CommandHistory")).Count == history, "No resolved values in history");
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);
    }
}

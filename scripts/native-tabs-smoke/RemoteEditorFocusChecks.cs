using Windows.Foundation;

public static partial class StartupHook
{
    // A selected tab, WebView2.FocusState and even Monaco.hasTextFocus() can
    // all be positive while the browser document has no keyboard focus.
    private static async Task CheckEditorReturnFocusAsync(object host, object ssh, object editor, object web)
    {
        var shell = Get(Get(Field(ssh, "_terminal"), "View"), "CoreWebView2");
        const string model = "Monaco.editor.getEditors()[0]";
        static async Task<string> Script(object target, string js) =>
            await (IAsyncOperation<string>)Call(target, "ExecuteScriptAsync", js)!;
        static async Task ExpectAsync(object target, string condition, string reason)
        {
            // Observe, never refocus. Wait for the old document to actually
            // hide, not for a machine-dependent tab animation duration.
            for (var i = 0; i < 80; i++)
            {
                if (await Script(target, condition) == "true") { Checks.Add(reason); return; }
                await Task.Delay(25);
            }
            throw new TimeoutException(reason);
        }

        var saved = await Script(web, model + ".getPosition()");
        void Select(object target, int round)
        {
            // Exercise all the work the app does after selection, including
            // the header's non-drag pointer release and the Ctrl+Tab fallback.
            if (round == 0) Call(host, "Select", target);
            else if (round == 1) Call(host, "SelectFromHeader", target);
            else Call(host, "Cycle", target == ssh);
            Check(Field(host, "_active") == target, "Selected the intended tab");
        }

        // Start inside the word "device", beyond any indentation stops.
        const int start = 5;
        await Script(web, model + ".setPosition({lineNumber:2,column:" + start + "})");
        for (var round = 0; round < 3; round++)
        {
            Select(ssh, round);
            await ExpectAsync(shell, "document.hasFocus() && document.activeElement === terminal.textarea",
                "SSH receives focus on return from Monaco");
            await ExpectAsync(web, "document.hidden", "Editor really hidden before reactivation");
            Select(editor, round);
            await ExpectAsync(web, "document.hasFocus() && " + model + ".hasTextFocus()",
                "Monaco document receives keyboard focus on tab return without a second click");
            Check(await Script(web, model + ".getPosition().column") == (start + round).ToString(),
                "Monaco retains its caret across the switch");
            // Route to the focused test HWND, not directly to the browser.
            PostSetupKey(0x27, 0x14d); // Right arrow, extended scan code
            await ExpectAsync(web, model + ".getPosition().column === " + (start + round + 1),
                "First navigation key after activation moves the editor caret exactly once");
            await ExpectAsync(shell, "document.hidden", "Shell really hidden before reactivation");
        }
        await Script(web, model + ".setPosition(" + saved + ")");
        Check(!(bool)Get(editor, "Dirty"), "Focus switches do not edit the document");
    }
}

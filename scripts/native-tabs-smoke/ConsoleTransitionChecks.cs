public static partial class StartupHook
{
    // Run in the disposable MOCK process. The intentional WinUI pauses must
    // not replace the stack sample collected by the separate stability suite.
    private static async Task CheckConsoleTransitionsAsync(object page, object vm)
    {
        await Until(() => !(bool)Get(vm, "IsBusy"), "Ready for console transitions");
        await ConnectMock(vm);
        var serial = Field(vm, "_serialService");
        var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
        var gate = (SemaphoreSlim)Field(page, "_xtermAppendGate");
        bool On() => (bool)Get(vm, "IsTerminalDirectInputEnabled");
        long Session() => (long)Get(vm, "TerminalDirectInputSessionId");
        long Displayed() => (long)Field(page, "_displayedDirectInputSessionId");
        bool Idle() => !(bool)Field(page, "_terminalOutputPumpRunning") && gate.CurrentCount == 1;
        void Enable(bool value) => Set(vm, "IsTerminalDirectInputEnabled", value);
        async Task<string> Script(string expression) =>
            await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", expression)!;
        async Task Browser(string condition, string description)
        {
            for (var i = 0; i < 100; i++)
            {
                if (await Script(condition) == "true") { Checks.Add(description); return; }
                await Task.Delay(50);
            }
            throw new TimeoutException(description);
        }
        async Task Echo(string marker)
        {
            if ((string)Get(vm, "SelectedActualPortName") != "MOCK") throw new InvalidOperationException("Expected MOCK");
            await InvokeAsync(serial, "SendBytesAsync", new byte[] { 1 }, marker, CancellationToken.None);
        }
        async Task Hold(string marker, bool stalled = false)
        {
            await Until(Idle, "Ready to hold " + marker);
            await Script($$"""
                (() => {
                    window.releaseRx = null;
                    const write = terminal.write;
                    terminal.write = function (text, done) {
                        if (!text.includes('{{marker}}')) return write.call(terminal, text, done);
                        terminal.write = {{(stalled ? "true" : "false")}} ? () => {} : write;
                        write.call(terminal, text, () => { window.releaseRx = done; });
                    };
                })()
                """);
            await Echo(marker);
            await Browser("appendWriting && !!window.releaseRx", "Held " + marker);
        }
        async Task ShowOnce(string marker) => await Browser($$"""
            (() => {
                const b = terminal.buffer.active;
                let count = 0;
                for (let i = 0; i < b.length; i++)
                    if (b.getLine(i).translateToString(true).includes('{{marker}}')) count++;
                return count === 1;
            })()
            """, "Displayed once " + marker);

        await Until(() => (bool)Get(vm, "CanEnableTerminalDirectInput"), "Console available");
        Enable(true);
        await Until(() => On() && Displayed() == Session() && Idle(), "Console ready");
        var initial = Session();
        var errors = Number(vm, "XtermAppendErrorCount");
        var layouts = Number(vm, "XtermLayoutErrorCount");
        await Hold("UI_PAUSE");
        await Script("window.originalPage = true; setTimeout(window.releaseRx, 140);");
        Thread.Sleep(3650);
        await Until(Idle, "Dispatcher resumed after a successful parse");
        Check(On() && Session() == initial && Displayed() == initial && Number(vm, "XtermAppendErrorCount") == errors,
            "A blocked UI did not retire a healthy renderer");
        await ShowOnce("UI_PAUSE");
        await Until(Idle, "Idle before delayed OFF");
        Enable(false);
        Thread.Sleep(650);
        await Until(() => Displayed() == 0 && (bool)Field(page, "_isXtermReady") && Idle(), "OFF finished");
        Check(await Script("window.originalPage === true") == "true" && Number(vm, "XtermLayoutErrorCount") == layouts,
            "Dispatcher delay during idle OFF did not reload the page");
        await ShowOnce("UI_PAUSE");

        Enable(true);
        await Until(() => On() && Displayed() == Session(), "Reopened before rapid toggles");
        foreach (var stalled in new[] { false, true })
        {
            var previous = Session();
            await Hold(stalled ? "STALLED" : "DELAYED", stalled);
            var tx = Number(serial, "WrittenByteCount");
            Enable(false);
            if (stalled) await Task.Delay(160);
            Enable(true);
            var current = Session();
            Check(On() && current != previous, "Replacement accepted");
            Call(vm, "QueueTerminalDirectInput", previous, "K");
            var marker = stalled ? "FRESH_AFTER_RELOAD" : "FRESH_AFTER_TOGGLE";
            await Echo(marker);
            await Until(() => On() && Session() == current && Displayed() == current && Idle(), "Replacement ready");
            await Browser($"directInputSessionId === {current} && !directInputLocked", "Replacement owns keyboard");
            await ShowOnce(marker);
            Check(Number(serial, "WrittenByteCount") == tx + 1, "No stale key or replay");
            Check((await Script("window.originalPage === true") == "true") != stalled,
                "Only an unresponsive parser needed a fresh document");
        }
        await InvokeAsync(vm, "DisconnectAsync", CancellationToken.None);
        Check(!On(), "Disconnected without reviving the console");
    }
}

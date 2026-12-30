public static partial class StartupHook
{
    private static async Task CheckDirectVisibilityAsync(object host, object first, object model)
    {
        var page = Call(host, "OpenTab", Call(Get(model, "TabGroup"), "NewTab"))!;
        var vm = Get(page, "Model");
        await Until(() => (bool)Field(page, "_isXtermReady") && !(bool)Get(vm, "IsBusy"), "Console tab ready");
        await ConnectMock(vm);
        await Until(() => (bool)Get(vm, "CanEnableTerminalDirectInput"), "Console input available");
        Set(vm, "IsTerminalDirectInputEnabled", true);
        await Until(() => (long)Field(page, "_displayedDirectInputSessionId") > 0, "Console input active");
        var session = (long)Get(vm, "TerminalDirectInputSessionId");
        var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
        var gate = (SemaphoreSlim)Field(page, "_xtermAppendGate");
        bool PumpRunning() => (bool)Field(page, "_terminalOutputPumpRunning");
        long RequestId() => (long)Field(page, "_nextXtermAppendRequestId");
        bool Active() => (bool)Get(vm, "IsTerminalDirectInputEnabled") &&
            (long)Field(page, "_displayedDirectInputSessionId") == session;
        async Task WaitForScript(string expression, string message)
        {
            for (var i = 0; i < 100; i++)
            {
                var result = await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", expression)!;
                if (result == "true") { Checks.Add(message); return; }
                await Task.Delay(50);
            }
            throw new TimeoutException(message);
        }

        // Inject identifiable bytes into this MOCK session's real RX buffer. No TX.
        void Inject(byte[] bytes)
        {
            var chunk = vm.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.ReceivedByteChunk")!
                .GetMethod("Capture")!.Invoke(null, [bytes]);
            Call(vm, "OnTerminalBytesReceived", Field(vm, "_terminalInputSerialGeneration"), chunk);
        }
        void Receive(int marker) => Inject(System.Text.Encoding.ASCII.GetBytes($"\r\nRXMARK{marker}\r\n"));
        Task CheckMarkers(string expected) => WaitForScript($$"""
            (() => {
                const b = terminal.buffer.active, markers = [];
                for (let i = 0; i < b.length; i++) {
                    const line = b.getLine(i).translateToString(true);
                    if (line.startsWith('RXMARK')) markers.push(line.slice(6));
                }
                return !document.hidden && directInputSessionId === {{session}} && markers.join('') === '{{expected}}';
            })()
            """, $"Visible console RX in order: {expected}");

        // The tick is already waiting for the gate when the host hides the tab.
        Check(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "Acquired console append gate");
        var before = RequestId();
        try
        {
            Receive(1);
            await Until(PumpRunning, "Console tick waiting for gate");
            Call(host, "Select", first);
            await WaitForScript("document.hidden", "Console hidden before gate release");
        }
        finally { gate.Release(); }
        await Until(() => !PumpRunning(), "Hidden tick released the gate");
        Check(Active() && RequestId() == before, "Small hidden updates wait for visibility");
        Receive(2);
        Call(host, "Select", page);
        await CheckMarkers("12");

        // This time the host posted the write. Withhold only its animation
        // frame so that completion depends on the real visibilitychange.
        Check(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "Acquired gate before posting");
        try
        {
            await WaitForScript("""
                (() => {
                    const schedule = window.requestAnimationFrame;
                    window.requestAnimationFrame = function (action) {
                        if (action !== drainAppendQueue) return schedule.call(window, action);
                        window.requestAnimationFrame = schedule;
                        window.heldConsoleFrame = true;
                        return 0;
                    };
                    return true;
                })()
                """, "Held the next console frame");
            Receive(3);
        }
        finally { gate.Release(); }
        await WaitForScript("window.heldConsoleFrame && appendDrainScheduled", "Console frame pending before hide");
        Call(host, "Select", first);
        await WaitForScript("document.hidden && !appendDrainScheduled && !appendWriting && !appendQueueLength()",
            "Hidden console drained without a frame");
        await Until(() => !PumpRunning(), "Console write acknowledged while hidden");
        Check(Active(), "Same console session after hidden acknowledgement");
        Receive(4);
        Call(host, "Select", page);
        await CheckMarkers("1234");
        Check(Active(), "Console input remained active after both tab switches");

        // Long-running hidden consoles must still advance the xterm parser.
        var serial = Field(vm, "_serialService");
        var tx = (long)Get(serial, "WrittenByteCount");
        Set(vm, "TerminalDirectInputLocalEcho", true);
        await WaitForScript("directInputLocalEcho", "Console local echo enabled");
        Call(host, "Select", first);
        await WaitForScript("document.hidden", "Console hidden for sustained RX");
        Receive(5);
        Inject(System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("\u001b[5n", 33))));
        var block = System.Text.Encoding.ASCII.GetBytes(
            string.Concat(Enumerable.Repeat(new string('B', 62) + "\r\n", 512)));
        for (var i = 0; i < 4; i++) Inject(block);
        await Until(() => (int)Get(vm, "PendingTerminalOutputBytes") < block.Length && !PumpRunning(),
            "Full batches drained while hidden");
        Check(Active() && (long)Get(serial, "WrittenByteCount") == tx,
            "Hidden status requests kept the session without initiating TX");
        Receive(6);
        Call(host, "Select", page);
        await CheckMarkers("123456");

        // Queue more than one 32 KiB display batch and start search on this
        // UI turn, before the next timer tick can consume the trailing marker.
        await Until(() => !PumpRunning() && gate.CurrentCount == 1, "Console idle before multi-batch search");
        var payload = System.Text.Encoding.ASCII.GetBytes(
            string.Concat(Enumerable.Repeat(new string('A', 70) + "\r\n", 560)) + "RX_SEARCH_END\r\n");
        Inject(payload);
        var search = InvokeAsync(page, "CaptureXtermDirectSearchAsync", session, CancellationToken.None);
        await search;
        var lines = (System.Collections.IEnumerable)Get(Get(search, "Result"), "Lines");
        Check(lines.Cast<object>().Any(row => (string)Get(row, "PayloadText") == "RX_SEARCH_END"),
            "Console search includes the final marker beyond the first 32 KiB");

        var txErrors = (long)Get(vm, "TxErrorCount");
        var displayErrors = (long)Get(vm, "XtermAppendErrorCount");
        Check(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "Hold rendering through console overflow");
        try
        {
            Inject(new byte[1024 * 1024 + 1]);
            Call(vm, "QueueTerminalDirectInput", session, "K");
            await Until(() => !(bool)Get(vm, "IsTerminalDirectInputEnabled"), "Input stopped before render gate release");
            Check((long)Get(serial, "WrittenByteCount") == tx && (long)Get(vm, "TxErrorCount") == txErrors &&
                (long)Get(vm, "XtermAppendErrorCount") == displayErrors + 1,
                "RX overflow blocked late input and recorded only a display error");
        }
        finally { gate.Release(); }
        await Until(() => (long)Field(page, "_displayedDirectInputSessionId") == 0, "Log view restored");

        // Hold an actual xterm parse callback beyond the idle timeout. The
        // native gate alone cannot simulate an unresponsive browser queue.
        foreach (var hide in new[] { true, false })
        {
            Set(vm, "IsTerminalDirectInputEnabled", true);
            session = (long)Get(vm, "TerminalDirectInputSessionId");
            await Until(Active, "New console session ready");
            displayErrors = (long)Get(vm, "XtermAppendErrorCount");
            Check(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "Serialize delayed parser test");
            try
            {
                await WaitForScript("""
                    (() => {
                        const write = terminal.write;
                        terminal.write = function (text, done) {
                            terminal.write = write;
                            write.call(terminal, text, () => { window.heldParse = true; });
                        };
                        return window.serialMonitorAppendDirectOutput('\r\nWaiting for RX\r\n', directInputSessionId, true, 0);
                    })()
                    """, "Held a direct browser acknowledgement");
                await WaitForScript("appendWriting && window.heldParse", "xterm is still writing");
                if (hide)
                {
                    Call(host, "Select", first);
                    await WaitForScript("document.hidden", "Hidden before console OFF");
                }
                Inject(new byte[1024 * 1024 + 1]);
                Set(vm, "IsTerminalDirectInputEnabled", false); // Before the next display tick.
            }
            finally { gate.Release(); }
            await Until(() => (long)Field(page, "_displayedDirectInputSessionId") == 0 && (bool)Field(page, "_isXtermReady"),
                "Stalled console released the display");
            if (hide) Call(host, "Select", page);
            Check((long)Get(vm, "XtermAppendErrorCount") == displayErrors + 1 &&
                (long)Get(vm, "TxErrorCount") == txErrors, "Same-turn OFF reported the overflow exactly once");
            Check((string)Get(vm, "SelectedActualPortName") == "MOCK", "Only inject mock telemetry");
            var marker = hide ? "HIDDEN_RESUMED" : "LOG_RESUMED";
            await InvokeAsync(serial, "SendBytesAsync", new byte[] { 1 }, marker, CancellationToken.None);
            await WaitForScript($$"""
                (() => {
                    const b = terminal.buffer.active;
                    for (let i = 0; i < b.length; i++)
                        if (b.getLine(i).translateToString(true).includes('{{marker}}')) return !directInputSessionId;
                    return false;
                })()
                """, $"Fresh RX visible after recovering Log view ({marker})");
        }
        await InvokeAsync(vm, "DisconnectAsync", CancellationToken.None);
    }
}

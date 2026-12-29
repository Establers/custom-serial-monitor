using System.Text.Json;

public static partial class StartupHook
{
    // Only in the disposable test process. No real ports or clipboard changes.
    private static async Task CheckSerialStabilityAsync(object host, object page, object vm)
    {
        var folder = Path.GetDirectoryName(Output)!;
        var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
        var presenter = Get(Get(host, "AppWindow"), "Presenter");
        var tab = new SoakTab(page, vm, web, folder, 3000);
        async Task<string> Script(string source) =>
            await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", source)!;
        bool Hidden() => (bool)Field(page, "_isWindowMinimized");
        async Task HideFor(int milliseconds)
        {
            try
            {
                Call(presenter, "Minimize");
                await Until(Hidden, "Window minimized");
                var before = tab.Generated;
                await Task.Delay(milliseconds);
                Check(tab.Generated > before, "MOCK RX advanced while hidden");
            }
            finally { Call(presenter, "Restore"); }
            await Until(() => !Hidden(), "Window restored");
        }

        await InvokeAsync(vm, "SetLogSaveDirectoryFromPickerAsync", folder);
        Check((string)Get(vm, "LogSaveDirectory") == folder, "Isolated file location");
        await InvokeAsync(vm, "ToggleFileLoggingAsync");
        await ConnectMock(vm);
        await Until(() => (bool)Get(vm, "FileLoggingActive"), "File recording");
        Set(vm, "MaxVisibleLogLines", 10000);
        Set(vm, "SelectedMockStressLinesPerSecond", tab.Rate);
        Set(vm, "SelectedMockStressBurstSize", 90);
        Set(vm, "IsMockStressEventInjectionEnabled", true);
        await Task.Delay(200);
        await InvokeAsync(vm, "StartMockStressAsync");
        await Until(() => tab.Generated >= 1000, "Active reception");

        var frameCount = Number(vm, "LateXtermFrameCount");
        Check(await Script("""
            (() => {
                const schedule = window.requestAnimationFrame;
                window.requestAnimationFrame = function (action) {
                    if (action !== drainAppendQueue) return schedule.call(window, action);
                    window.requestAnimationFrame = schedule;
                    return setTimeout(() => schedule.call(window, action), 120);
                };
                return true;
            })()
            """) == "true", "Delayed a single live frame");
        await Until(() => Number(vm, "LateXtermFrameCount") > frameCount, "Live frame delay recorded");

        // Reject one restore BEFORE parsing. New live arrivals can hide a hole
        // if only the final sequence, rather than the whole buffer, is checked.
        Check(await Script("""
            (() => {
                const append = window.serialMonitorAppendLog;
                window.serialMonitorAppendLog = (text, follow, requestId, catchUp) => {
                    if (!catchUp) return append(text, follow, requestId, catchUp);
                    window.serialMonitorAppendLog = append;
                    window.rejectedRestore = true;
                    postAppendResult({requestId}, false, 'injected failure');
                    return true;
                };
                return true;
            })()
            """) == "true", "Armed one restore rejection");
        var fullBefore = Number(vm, "FullXtermRerenderRequestCount");
        await HideFor(400);
        await Task.Delay(1400);
        Check(await Script("window.rejectedRestore") == "true", "Rejected a real delta");
        var repaired = await ReadScreenAsync(tab, int.MaxValue);
        Check(Number(vm, "FullXtermRerenderRequestCount") > fullBefore &&
            repaired.First == 1 && repaired.Gaps == 0 && repaired.Last > 2500,
            $"Automatic recovery without a second minimize: {repaired}");

        var monitor = Get(host, "Responsiveness");
        var oldStalls = Number(monitor, "StallCount");
        var oldHangs = Number(monitor, "LongDelayCount");
        var dispatcher = Field(vm, "_logBatchDispatcher");
        var reduced = Number(dispatcher, "PressureBatchCount");
        // A deliberate UI-only delay. The monitor and writer must remain live.
        Thread.Sleep(1450);
        await Until(() => Number(monitor, "StallCount") > oldStalls &&
            Number(monitor, "LongDelayCount") > oldHangs, "UI delay detected");
        await Until(() => Number(dispatcher, "PressureBatchCount") > reduced, "Reduced refresh work");
        var diagnostics = vm.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.RuntimeDiagnostics")!;
        var path = (string)diagnostics.GetProperty("LastUiDelayPath")!.GetValue(null)!;
        await Until(() => File.Exists(path), "UI diagnostic saved");
        await Task.Delay(300);
        var diagnostic = await File.ReadAllTextAsync(path);
        Check(diagnostic.Contains("recovered") && !diagnostic.Contains("mock serial sample"),
            "Recovery logged without device text");
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-delay.txt"), diagnostic);
        await Until(() => !(bool)Get(monitor, "UnderPressure"), "Normal cadence recovered");

        await HideFor(4500);
        var target = tab.Generated;
        var latest = await WaitForScreenAsync(tab, target, false);
        Check(latest.Last >= target && Number(vm, "SuspendedXtermQueueCollapseCount") > 0,
            "Restore after exceeding the history bound");
        for (var i = 0; i < 3; i++)
        {
            await HideFor(250);
            await Task.Delay(35);
        }
        await InvokeAsync(vm, "StopMockStressAsync");
        await Task.Delay(750);
        await InvokeAsync(vm, "DisconnectAsync", CancellationToken.None);
        if ((bool)Get(vm, "FileLoggingEnabled")) await InvokeAsync(vm, "ToggleFileLoggingAsync");
        await WaitForScreenAsync(tab, tab.Generated, true);
        var screen = await ReadScreenAsync(tab, int.MaxValue);
        var disk = await Task.Run(() => ScanLogs(folder));
        var counters = Counters(tab);
        await File.WriteAllTextAsync(Path.Combine(folder, "stability.json"),
            JsonSerializer.Serialize(new { counters, disk, screen, repaired }));
        Check(screen.Last == tab.Generated && !screen.Busy && screen.Gaps == 0 &&
            screen.Count >= Number(tab.Log, "CurrentVisibleLineCount") - disk.Trailing,
            "Exact retained suffix");
        Check(disk.Gaps == 0 && disk.Count == tab.Generated && disk.Last == tab.Generated &&
            disk.Rows == Number(tab.Writer, "DurableLineCount") && disk.Rows == Number(tab.Writer, "AcceptedLineCount"),
            "Sequential file through delay and restore");
        Check(Errors(tab).Count == 0, "No unexpected pipeline errors");
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Closed cleanly");
    }
}

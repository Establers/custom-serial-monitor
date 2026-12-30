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
        async Task HideFor(int milliseconds, bool exceedLimit = false)
        {
            try
            {
                Call(presenter, "Minimize");
                await Until(Hidden, "Window minimized");
                var before = tab.Generated;
                var previous = Number(vm, "SuspendedXtermQueueCollapseCount");
                await Task.Delay(milliseconds);
                if (exceedLimit)
                {
                    var received = tab.Generated - before;
                    await Until(() => tab.Generated - before > Number(vm, "MaxVisibleLogLines") &&
                        Number(vm, "SuspendedXtermQueueCollapseCount") > previous,
                        $"Exceeded retention while hidden ({received} records at {milliseconds}ms)");
                }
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
        // A regular MOCK line queued immediately before Start can reach the
        // verification worker after the generator has switched to stress RX.
        var malformed = Number(vm, "MockMalformedSequenceCount");
        Call(vm, "VerifyMockSequenceLine", "INFO mock serial sample #13 on MOCK at 115200");
        Call(vm, "VerifyMockSequenceLine", "WARN mock threshold reached #11");
        Check(Number(vm, "MockMalformedSequenceCount") == malformed, "Delayed regular MOCK samples");
        await TrackLayoutCallsAsync(web);
        var bridgeRefreshes = 0;
        void ObserveStatus(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "BridgeStateText") bridgeRefreshes++;
        }
        var source = (System.ComponentModel.INotifyPropertyChanged)vm;
        source.PropertyChanged += ObserveStatus;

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

        await HideFor(4500, exceedLimit: true);
        var target = tab.Generated;
        var latest = await WaitForScreenAsync(tab, target, false);
        Check(latest.Last >= target && Number(vm, "SuspendedXtermQueueCollapseCount") > 0,
            $"Restore after exceeding the history bound, target={target}, screen={latest}");
        for (var i = 0; i < 3; i++)
        {
            await HideFor(250);
            await Task.Delay(35);
        }
        source.PropertyChanged -= ObserveStatus;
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
        Check(bridgeRefreshes <= 1, $"Idle bridge refreshes during ordinary RX: {bridgeRefreshes}");
        var calls = await Script("window.layoutCalls");
        Check(calls == "{\"font\":0,\"scrollback\":0}", $"Unchanged settings on restore: {calls}");
        // A hidden tab with no more RX still needs to apply the latest settings.
        var size = Number(vm, "XtermFontSize") == 14 ? 13 : 14;
        try
        {
            Call(presenter, "Minimize");
            await Until(Hidden, "Hidden before settings change");
            Set(vm, "XtermFontSize", size);
            Set(vm, "MaxVisibleLogLines", 20000);
        }
        finally { Call(presenter, "Restore"); }
        await Until(() => !Hidden(), "Restored after settings change");
        await Until(() => Number(vm, "LastAppliedXtermScrollbackSize") == 20000, "Restored scrollback size");
        Check(await Script("terminal.options.fontSize") == size.ToString() &&
            await Script("terminal.options.scrollback") == "20000", "Restored hidden settings without traffic");
        await CheckLogRestoreOverlayAsync(host, page, vm);
        await CheckDirectVisibilityAsync(host, page, vm);
        await CheckStalledLogAsync(host, folder);
        await CheckStalledWindowExitAsync(host, monitor, Path.GetDirectoryName(path)!);
        Check((bool)Field(host, "_allowClose"), "Closed cleanly");
    }

    private sealed class StalledContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    private static async Task CheckStalledLogAsync(object host, string folder)
    {
        var store = Field(host, "_sshProfiles");
        var library = store.GetType().Assembly;
        var profile = Activator.CreateInstance(library.GetType("SerialMonitor.Ssh.SshProfile")!,
            "Log test", "board.invalid", 22, "test", null)!;
        var tab = Activator.CreateInstance(host.GetType().Assembly.GetType("SerialMonitor.WinUI.SshTab")!,
            Members, null, [host, store, profile], null)!;
        var start = (Task)library.GetType("SerialMonitor.Ssh.SshOutputLog")!.GetMethod("StartAsync")!
            .Invoke(null, [folder, profile, CancellationToken.None])!;
        await start;
        var log = Get(start, "Result");
        tab.GetType().GetField("_outputLog", Members)!.SetValue(tab, log);
        // The presentation task cannot resume on the original dispatcher.
        tab.GetType().GetField("_logClosed", Members)!.SetValue(tab, new TaskCompletionSource().Task);
        Check((bool)Call(log, "TryWrite", new ReadOnlyMemory<byte>("final sample"u8.ToArray()))!, "SSH output accepted");
        await InvokeAsync(tab, "ShutdownTabAsync").WaitAsync(TimeSpan.FromSeconds(8));
        var path = (string)Get(log, "FilePath");
        Check(CanOpenExclusively(path) && File.ReadAllText(path) == "final sample",
            "SSH writer drained without waiting for the UI observer");
    }

    // Hold the ordinary response in this disposable app only. Leave the native
    // window pump running, as when Windows can resize an unresponsive XAML view.
    private static async Task CheckStalledWindowExitAsync(object host, object monitor, string directory)
    {
        var poster = monitor.GetType().GetFields(Members).Single(f => f.FieldType == typeof(Func<Action, bool>));
        var original = poster.GetValue(monitor);
        var posts = 0;
        poster.SetValue(monitor, new Func<Action, bool>(_ => { Interlocked.Increment(ref posts); return true; }));
        try
        {
            await Until(() => Volatile.Read(ref posts) > 0, "Held the normal dispatcher response");
            await Task.Delay(5500);
            var context = SynchronizationContext.Current;
            Task closing;
            try
            {
                // Even continuations captured by the close request must be
                // able to finish without the unresponsive synchronization context.
                SynchronizationContext.SetSynchronizationContext(new StalledContext());
                closing = InvokeAsync(host, "ShutdownWindowAsync");
            }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
            await closing.WaitAsync(TimeSpan.FromSeconds(15));
            Check(Volatile.Read(ref posts) == 2, "Bounded recovery via the window and high priority queue");
            var path = Path.Combine(directory, "last_ui_dispatch.txt");
            Check(File.Exists(path) && File.ReadAllText(path).Contains("priority responded"),
                "Window and priority response recorded independently of normal dispatch");
        }
        finally { poster.SetValue(monitor, original); }
    }
}

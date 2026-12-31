public static partial class StartupHook
{
    private static async Task CheckLogRestoreOverlayAsync(object host, object first, object model)
    {
        var page = Call(host, "OpenTab", Call(Get(model, "TabGroup"), "NewTab"))!;
        var vm = Get(page, "Model");
        await Until(() => (bool)Field(page, "_isXtermReady") && !(bool)Get(vm, "IsBusy") &&
            !(bool)Field(page, "_fullXtermRerenderRunning"), "Restore test tab ready");
        var web = Field(page, "XtermLogWebView");
        async Task<string> Script(string source) =>
            await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", source)!;

        // Keep a real delta restore waiting for the queue while a display change requests a full redraw.
        Check(await Script("""
            (() => {
                const idle = window.serialMonitorGetAppendQueueState;
                const covered = () => document.getElementById('restoreOverlay').classList.contains('visible');
                const initialRows = getParsedLogLineIdCount();
                let waiting = true;
                window.serialMonitorGetAppendQueueState = () =>
                    covered() && (waiting || getParsedLogLineIdCount() > initialRows) ? { queueLength: 1, writing: true } : idle();
                window.startRestore = () => { waiting = false; };
                window.releaseRestore = () => { window.serialMonitorGetAppendQueueState = idle; };
                const begin = window.serialMonitorBeginReplaceLog;
                window.serialMonitorBeginReplaceLog = (...args) => {
                    window.redrawCovered = covered();
                    return begin(...args);
                };
                return true;
            })()
            """) == "true", "Installed restore observation on disposable tab");
        Call(host, "Select", first);
        var type = vm.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogLine")!;
        var factory = type.GetMethod("Rx")!;
        var lines = Array.CreateInstance(type, 6000);
        for (var i = 0; i < lines.Length; i++)
            lines.SetValue(factory.Invoke(null, [$"row {i}", null, (long)i + 1, false, null, Type.Missing, null, null]), i);
        Call(Get(vm, "Log"), "AddRange", lines);
        Check(Number(vm, "SuspendedXtermPendingLineCount") == lines.Length, "Hidden tab queued a large delta");
        Call(host, "Select", page);
        var overlay = Field(page, "LogRestoreOverlay");
        var bar = Field(page, "LogRestoreProgressBar");
        var pending = Field(page, "LogRestorePending");
        var ring = Field(page, "LogRestoreSpin");
        var spin = Field(ring, "Spin");
        var slide = Field(page, "LogRestoreSlide");
        await Until(() => Get(overlay, "Visibility").ToString() == "Visible" &&
            (double)Get(bar, "ActualWidth") > 0 && Get(pending, "Visibility").ToString() == "Visible",
            "Delta shows the moving bar before its first acknowledgement");
        Check((double)Get(Field(ring, "Arc"), "ActualWidth") > 0 &&
            Tree(overlay).Count(el => el.GetType().Name == "ProgressBar") == 1 &&
            !Tree(overlay).Any(el => el.GetType().Name is "TextBlock" or "Image"),
            "Restore shows only the spinner and progress bar");
        // Request the same redraw as a timestamp toggle without changing the other tabs' settings.
        Call(page, "QueueFullXtermRerender", "timestamp display change", false, false);
        await Until(() => (bool)Field(page, "_fullXtermRerenderRunning"), "Redraw queued during restore");
        // Allow the write, then hold the final idle check through a progress tick.
        await Script("window.startRestore()");
        await Until(() => (double)Get(bar, "Value") > 0 && Get(pending, "Visibility").ToString() == "Collapsed" &&
            Call(slide, "GetCurrentState")!.ToString() == "Stopped", "Measured progress replaced the moving segment");
        await Script("window.releaseRestore()");
        await Until(() => !(bool)Field(page, "_fullXtermRerenderRunning"), "Full redraw finished");
        Check(await Script("window.redrawCovered") == "true", "Delta completion does not hide the full redraw");
        Check(Get(overlay, "Visibility").ToString() == "Collapsed" && Call(spin, "GetCurrentState")!.ToString() == "Stopped" &&
            Call(slide, "GetCurrentState")!.ToString() == "Stopped" &&
            !(bool)Get(Field(page, "_logRestoreProgressTimer"), "IsRunning"), "Native animations and timer stopped");
        Check(await Script("document.getElementById('restoreOverlay').getAnimations({subtree:true}).length") == "0",
            "Web progress animation stopped");
        await InvokeAsync(host, "CloseTabAsync", page);
    }
}

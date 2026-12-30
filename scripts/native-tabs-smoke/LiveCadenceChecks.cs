using System.Diagnostics;
using System.Text.Json;

public static partial class StartupHook
{
    // Measure only renders where the final numbered record changed. This
    // includes source timing, the WinUI queue, WebView2 transport and xterm.
    private static async Task CheckLiveCadenceAsync(object host, object page, object model)
    {
        var folder = Path.GetDirectoryName(Output)!;
        var web = Get(Field(page, "XtermLogWebView"), "CoreWebView2");
        var tab = new SoakTab(page, model, web, folder, 0);
        async Task<string> Script(string code) =>
            await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", code)!;

        await InvokeAsync(model, "SetLogSaveDirectoryFromPickerAsync", folder);
        Check((string)Get(model, "LogSaveDirectory") == folder, "Isolated file location");
        await InvokeAsync(model, "ToggleFileLoggingAsync");
        await ConnectMock(model);
        await Until(() => (bool)Get(model, "FileLoggingActive"), "Recording");

        // Isolate the fast path with ordinary 500ms MOCK samples before
        // benchmarking. Only this test tab ignores system load for the probe.
        // Never override the host monitor or the measured workload.
        var dispatcher = Field(model, "_logBatchDispatcher");
        var timer = Field(dispatcher, "_timer");
        var monitor = Get(model, "UiMonitor");
        try
        {
            Set(model, "UiMonitor", null!);
            Call(timer, "Stop");
            var before = Number(tab.Log, "DisplayedLineCount");
            await Until(() => Number(tab.Log, "DisplayedLineCount") >= before + 2,
                "Ready RX advances without a timer tick");
        }
        finally
        {
            Set(model, "UiMonitor", monitor);
            Call(timer, "Start");
        }
        Check(ReferenceEquals(Get(model, "UiMonitor"), Get(host, "Responsiveness")), "Load control restored");
        Set(model, "MaxVisibleLogLines", 200000);
        Set(model, "IsMockStressEventInjectionEnabled", true);

        Check(await Script("""
            (() => {
              const samples = window.rxFrames = { times: [], ids: [] };
              window.rxSubscription = terminal.onRender(() => {
                const b = terminal.buffer.active, last = b.baseY + b.cursorY;
                for (let i = last; i >= Math.max(0, last-3); i--) {
                  const text = b.getLine(i)?.translateToString(true) || '';
                  const id = Number(text.match(/\b(\d{6,}) (?:INFO|WARN|FAULT|ERROR) /)?.[1]);
                  if (!id) continue;
                  if (id !== samples.ids.at(-1)) {
                    samples.times.push(performance.now());
                    samples.ids.push(id);
                  }
                  break;
                }
              });
              return true;
            })()
            """) == "true", "Installed render observer");
        var samples = new List<object>();
        foreach (var (rate, burst) in new[] { (500, 10), (2000, 40), (10000, 300) })
        {
            Set(model, "SelectedMockStressLinesPerSecond", rate);
            Set(model, "SelectedMockStressBurstSize", burst);
            if (!(bool)Get(model, "IsMockStressRunning")) await InvokeAsync(model, "StartMockStressAsync");
            await Task.Delay(1900);
            Check((int)Get(model, "SelectedMockStressLinesPerSecond") == rate, "Rate applied");
            Check((int)Get(model, "SelectedMockStressBurstSize") == burst, "Burst applied");
            if (rate == 2000) await CheckWindowMoveAsync(host, tab);
            await Script("rxFrames.times.length = rxFrames.ids.length = 0");
            var first = tab.Generated;
            var pressure = Number(dispatcher, "PressureBatchCount");
            var start = GC.GetTotalAllocatedBytes(false);
            var clock = Stopwatch.StartNew();
            var beat = new Timing();
            while (clock.Elapsed.TotalSeconds < 10)
            {
                var at = clock.Elapsed;
                await Task.Delay(20);
                beat.Add((clock.Elapsed - at).TotalMilliseconds);
            }
            var amount = tab.Generated - first;
            var bytes = GC.GetTotalAllocatedBytes(false) - start;
            var frames = JsonSerializer.Deserialize<JsonElement>(await Script("""
                (() => {
                  const {times, ids} = rxFrames;
                  const gaps = times.slice(1).map((t,i) => t-times[i]).sort((a,b) => a-b);
                  const quantile = p => gaps[Math.ceil(gaps.length*p)-1];
                  return {count: gaps.length, unordered: ids.some((id,i) => i>0 && id<=ids[i-1]),
                    p50: quantile(.5), p95: quantile(.95), p99: quantile(.99), max: gaps.at(-1),
                    over50: gaps.filter(t => t>50).length, over100: gaps.filter(t => t>100).length,
                    over250: gaps.filter(t => t>250).length};
                })()
                """));
            var reduced = Number(dispatcher, "PressureBatchCount") - pressure;
            samples.Add(new { rate, burst, amount, bytes, reduced, beat = beat.Summary(), frames });
            Check(amount > 0 && frames.GetProperty("count").GetInt32() > 50, "Continuous render samples");
            Check(!frames.GetProperty("unordered").GetBoolean(), "Monotonic rendered sequence");
        }
        await InvokeAsync(model, "StopMockStressAsync");
        await Task.Delay(550);
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);
        if ((bool)Get(model, "FileLoggingEnabled")) await InvokeAsync(model, "ToggleFileLoggingAsync");
        await WaitForScreenAsync(tab, tab.Generated, true);
        await Script("rxSubscription.dispose()");
        var screen = await ReadScreenAsync(tab, int.MaxValue);
        var disk = await Task.Run(() => ScanLogs(folder));
        var counters = Counters(tab);
        await File.WriteAllTextAsync(Path.Combine(folder, "single.json"),
            JsonSerializer.Serialize(new { counters, screen, disk, samples }));
        Check(screen.Last == tab.Generated && screen.Count == tab.Generated &&
            screen.Gaps == 0 && !screen.Busy, "Complete numbered history");
        Check(disk.Count == tab.Generated && disk.Last == tab.Generated && disk.Gaps == 0, "Exact file sequence");
        Check(disk.Rows == Number(tab.Writer, "DurableLineCount") && disk.Rows == Number(tab.Writer, "AcceptedLineCount"),
            "All accepted rows written");
        Check(Errors(tab).Count == 0, "No pipeline errors");
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "Clean shutdown");
    }
}

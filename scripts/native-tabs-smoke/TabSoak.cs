using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

public static partial class StartupHook
{
    private sealed record SoakTab(object Page, object Model, object Web, string Folder, int Rate)
    {
        public int BridgeRefreshes;
        public int ConnectionRefreshes;
        public long Generated => Number(Model, "MockGeneratedLineCount");
        public object Writer => Field(Model, "_fileLogWriter");
        public object Detector => Field(Model, "_eventDetector");
        public object Log => Get(Model, "Log");
    }

    private static long Number(object target, string property) => Convert.ToInt64(Get(target, property));

    private static async Task<SoakTab[]> PrepareSoakAsync(object host, object window, int multiplier, bool reconnect)
    {
        var tabs = new List<SoakTab>();
        foreach (var rate in new[] { 260, 400, 660, 1000 })
        {
            var page = tabs.Count == 0 ? window : Call(host, "OpenTab", Call(Field(host, "_group"), "NewTab"))!;
            var vm = Field(page, "_viewModel");
            Set(Get(vm, "SerialTab"), "Alias", $"Soak{tabs.Count + 1}");
            var folder = Path.Combine(Path.GetDirectoryName(Output)!, $"tab-{tabs.Count + 1}");
            Directory.CreateDirectory(folder);
            await InvokeAsync(vm, "SetLogSaveDirectoryFromPickerAsync", folder);
            Check((string)Get(vm, "LogSaveDirectory") == folder, "Isolated log folder");
            Set(vm, "SizeRotationEnabled", true);
            Set(vm, "SizeRotationMegabytesText", "8");
            await InvokeAsync(vm, "ToggleFileLoggingAsync");
            await ConnectMock(vm);
            await Until(() => (bool)Get(vm, "FileLoggingActive") && (bool)Field(page, "_isXtermReady"),
                "Log writer and terminal ready");
            if (tabs.Count >= 2) Set(vm, "MaxVisibleLogLines", tabs.Count == 2 ? 20000 : 5000);
            else if (reconnect) Set(vm, "MaxVisibleLogLines", 50_000);
            Set(vm, "SelectedMockStressLinesPerSecond", rate * multiplier);
            Set(vm, "SelectedMockStressBurstSize", rate * multiplier / 20);
            Set(vm, "IsMockStressEventInjectionEnabled", true);
            var tab = new SoakTab(page, vm, Get(Field(page, "XtermLogWebView"), "CoreWebView2"), folder, rate * multiplier);
            tabs.Add(tab);
            ((System.ComponentModel.INotifyPropertyChanged)vm).PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == "BridgeStateText") tab.BridgeRefreshes++;
                if (args.PropertyName == "ConnectionStateText") tab.ConnectionRefreshes++;
            };
            await TrackLayoutCallsAsync(tab.Web);
        }
        return tabs.ToArray();
    }

    private static async Task TrackLayoutCallsAsync(object web)
    {
        const string script = """
            (() => {
                const counts = window.layoutCalls = { font: 0, scrollback: 0 };
                for (const [key, name] of [['font','serialMonitorSetFont'], ['scrollback','serialMonitorSetScrollback']]) {
                    const original = window[name];
                    window[name] = (...args) => { counts[key]++; return original(...args); };
                }
                // Time in the WebView clock domain, without polling over the bridge.
                const restores = window.restoreSamples = [];
                let current;
                const show = window.serialMonitorShowRestoreOverlay;
                const begin = window.serialMonitorBeginReplaceLog;
                const hide = window.serialMonitorHideRestoreOverlay;
                const parsed = postAppendResult;
                window.serialMonitorShowRestoreOverlay = (...args) => {
                    current = { start: performance.now(), full: false };
                    return show(...args);
                };
                window.serialMonitorBeginReplaceLog = (...args) => {
                    if (current) current.full = true;
                    return begin(...args);
                };
                postAppendResult = (item, success, error) => {
                    if (current && success) current.firstMs ??= performance.now() - current.start;
                    return parsed(item, success, error);
                };
                window.serialMonitorHideRestoreOverlay = (...args) => {
                    const result = hide(...args);
                    if (current?.firstMs !== undefined && restores.length < 1024) {
                        restores.push({ full: current.full, firstMs: current.firstMs, ms: performance.now() - current.start });
                    }
                    current = null;
                    return result;
                };
                return true;
            })()
            """;
        var value = await (Windows.Foundation.IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", script)!;
        if (value != "true") throw new InvalidOperationException("Cannot observe terminal settings.");
    }

    // Read the real terminal, independent of the host's last-dispatched sequence.
    private sealed record Screen(long First, long Last, int Count, int Gaps, bool Busy, bool Overlay,
        int HistoryRows, int MetadataSlots, int MetadataCount);
    private static async Task<Screen> ReadScreenAsync(SoakTab tab, int rows)
    {
        var script = $$"""
            (() => {
                const b = terminal.buffer.active, queue = window.serialMonitorGetAppendQueueState();
                let First = 0, Last = 0, Count = 0, Gaps = 0;
                for (let i = Math.max(0, b.length - {{rows}}); i < b.length; i++) {
                    const m = b.getLine(i).translateToString(true).match(/\b(\d{6,}) (?:INFO|WARN|FAULT|ERROR) /);
                    if (!m) continue;
                    const n = Number(m[1]);
                    if (!Count) First = n;
                    else if (Last + 1 !== n) Gaps++;
                    Count++;
                    Last = n;
                }
                const overlay = document.getElementById('restoreOverlay').classList.contains('visible');
                return {First, Last, Count, Gaps, Busy: overlay || queue.writing || queue.queueLength > 0,
                    Overlay: overlay, HistoryRows: b.length, MetadataSlots: parsedLogLineIds.length,
                    MetadataCount: parsedLogLineIdCount};
            })()
            """;
        var op = (Windows.Foundation.IAsyncOperation<string>)Call(tab.Web, "ExecuteScriptAsync", script)!;
        return JsonSerializer.Deserialize<Screen>(await op.AsTask().WaitAsync(TimeSpan.FromSeconds(30)))!;
    }

    private static async Task<Screen> WaitForScreenAsync(SoakTab tab, long target, bool drain,
        List<object>? samples = null)
    {
        var timer = Stopwatch.StartNew();
        Screen screen;
        do
        {
            await Task.Delay(40);
            var started = timer.Elapsed;
            screen = await ReadScreenAsync(tab, 128);
            samples?.Add(new
            {
                ms = timer.Elapsed.TotalMilliseconds, readMs = (timer.Elapsed - started).TotalMilliseconds,
                screen.Last, screen.Overlay, screen.Busy, writes = Number(tab.Model, "XtermAppendBatchCount"),
                pending = Number(tab.Model, "PendingVisualLineCount")
            });
            if (screen.Last >= target && !screen.Overlay && (!drain || !screen.Busy)) break;
        } while (timer.Elapsed.TotalSeconds < (drain ? 30 : 5));
        return screen;
    }

    private static object Counters(SoakTab tab) => new
    {
        tab.Rate, tab.Generated, tab.BridgeRefreshes, tab.ConnectionRefreshes,
        parsed = Number(tab.Model, "MockLastParsedSequence"),
        accepted = Number(tab.Writer, "AcceptedLineCount"), durable = Number(tab.Writer, "DurableLineCount"),
        fileQueue = Number(tab.Writer, "PendingRequestCount"), uiQueue = Number(tab.Model, "TotalPendingUiCount"),
        events = Number(tab.Detector, "DetectedEventCount"), eventQueue = Number(tab.Detector, "PendingInputLineCount"),
        suspended = Number(tab.Model, "SuspendedXtermPendingLineCount"),
        collapses = Number(tab.Model, "SuspendedXtermQueueCollapseCount"),
        full = Number(tab.Model, "FullXtermRerenderRequestCount"),
        appends = Number(tab.Model, "XtermAppendBatchCount"),
        lateFrames = Number(tab.Model, "LateXtermFrameCount"),
        lastFullReason = Get(tab.Model, "LastFullXtermRerenderReason"),
        lastLayoutError = Get(tab.Model, "LastXtermLayoutError"),
        lastAppendError = Get(tab.Model, "LastXtermAppendError"),
        visible = Number(tab.Log, "CurrentVisibleLineCount"), retained = Number(tab.Log, "RetainedMemoryBytes"),
        budget = Number(tab.Log, "RetainedMemoryByteLimit"), cap = Number(tab.Model, "MaxVisibleLogLines"),
        errors = Errors(tab)
    };

    private static Dictionary<string, long> Errors(SoakTab tab)
    {
        var errors = new Dictionary<string, long>();
        void Collect(object target, params string[] names)
        {
            foreach (var name in names)
            {
                var value = Number(target, name);
                if (value > 0) errors[name] = value;
            }
        }
        Collect(tab.Model, "MockMissingSequenceCount", "MockDuplicateSequenceCount", "MockOutOfOrderSequenceCount",
            "MockMalformedSequenceCount", "RecordedUiDropCount", "XtermAppendErrorCount", "XtermLayoutErrorCount");
        Collect(tab.Writer, "DroppedLineCount", "AbandonedLineCount", "UncertainLineCount", "FileErrorCount",
            "FileIoTimeoutCount", "LifecycleErrorCount");
        Collect(tab.Detector, "ErrorCount", "DroppedInputLineCount", "DroppedOutputEventCount");
        return errors;
    }

    private sealed record WebProcess(int Pid, string Kind, long PrivateBytes);

    private static long WebPrivateMiB(object web) =>
        ReadWebMemory(WebProcessIds(web)).Sum(p => p.PrivateBytes) / 1048576;

    // WebView2 objects belong to the dispatcher. Pass only values to the
    // worker so sampling process memory doesn't stall the UI being measured.
    private static List<(int Pid, string Kind)> WebProcessIds(object web)
    {
        var ids = new List<(int, string)>();
        foreach (var info in (IEnumerable)Call(Get(web, "Environment"), "GetProcessInfos")!)
            ids.Add(((int)Number(info, "ProcessId"), Get(info, "Kind").ToString()!));
        return ids;
    }

    private static List<WebProcess> ReadWebMemory(List<(int Pid, string Kind)> ids)
    {
        var result = new List<WebProcess>();
        foreach (var (pid, kind) in ids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                result.Add(new(pid, kind, process.PrivateMemorySize64));
            }
            catch (ArgumentException) { } // Process exited after enumeration.
        }
        return result;
    }

    private sealed class Timing
    {
        private readonly List<double> _samples = [];
        private int _reported;
        public void Add(double ms) => _samples.Add(ms);
        public object Summary(bool interval = false)
        {
            var values = _samples.Skip(interval ? _reported : 0).Order().ToArray();
            _reported = _samples.Count;
            double P(double quantile) => values.Length == 0 ? 0 :
                Math.Round(values[(int)Math.Ceiling(values.Length * quantile) - 1], 2);
            return new
            {
                count = values.Length, p50 = P(.5), p95 = P(.95), p99 = P(.99), max = P(1),
                over250 = values.Count(x => x >= 250), over1000 = values.Count(x => x >= 1000),
                over5000 = values.Count(x => x >= 5000)
            };
        }
    }

    private static async Task RunSoakAsync(object host, object window, int seconds, int multiplier, bool grouped)
    {
        var reconnect = Environment.GetEnvironmentVariable("SERIAL_TABS_RECONNECT") == "1";
        var tabs = await PrepareSoakAsync(host, window, multiplier, reconnect);
        var rotation = reconnect ? new ReconnectSoak(tabs) : null;
        var singleCore = Environment.GetEnvironmentVariable("SERIAL_TABS_SINGLE_CORE") == "1";
        if (singleCore)
        {
            // Only this disposable app, after its WebViews have started.
            using var app = Process.GetCurrentProcess();
            var allowed = app.ProcessorAffinity.ToInt64();
            var chosen = allowed & -allowed;
            app.ProcessorAffinity = (nint)chosen;
            app.Refresh();
            Check(chosen != 0 && app.ProcessorAffinity.ToInt64() == chosen, "Single logical processor");
        }
        if (grouped)
        {
            var drop = host.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.TabDrop")!;
            void Move(int i, int to, string side) =>
                Call(host, "MoveTab", tabs[i].Page, tabs[to].Page, Enum.Parse(drop, side), -1);
            Move(2, 0, "Right");
            Move(1, 0, "Bottom");
            Move(3, 2, "Bottom");
            await Until(() => tabs.All(t => Get(t.Page, "Visibility").ToString() == "Visible" &&
                (double)Get(Field(t.Page, "XtermLogWebView"), "ActualHeight") > 60), "All four terminals visible");
        }
        var folder = Path.GetDirectoryName(Output)!;
        var beat = new Timing();
        var blockingGc = new Timing();
        var lastBlocking = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
        var lastGen2 = GC.CollectionCount(2);
        var select = new Timing();
        var fresh = new Timing();
        var slow = new List<object>();
        using var process = Process.GetCurrentProcess();
        var startCpu = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        bool stop = false;
        int stalls = 0, timeouts = 0, screenGaps = 0, switches = 0;
        var lastSwitch = TimeSpan.Zero;
        var selected = tabs[^1];
        async Task<TimeSpan> WakeAsync()
        {
            // Timestamp the timer before posting the continuation to WinUI.
            await Task.Delay(50).ConfigureAwait(false);
            return elapsed.Elapsed;
        }
        async Task HeartbeatAsync()
        {
            // Resume on the WinUI thread. A background timer would miss UI stalls.
            var thread = Environment.CurrentManagedThreadId;
            while (!stop)
            {
                var at = elapsed.Elapsed;
                var gc = GC.GetTotalPauseDuration();
                var wake = await WakeAsync();
                if (thread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("Left UI thread");
                var ms = (elapsed.Elapsed - at).TotalMilliseconds;
                beat.Add(ms);
                // Sample only after a Gen2 collection. Two full blocking GCs
                // between beats can yield just the last one. Keep total pause
                // time in progress.jsonl as the independent cumulative measure.
                var gen2 = GC.CollectionCount(2);
                if (gen2 != lastGen2)
                {
                    lastGen2 = gen2;
                    var gcInfo = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                    if (gcInfo.Index > lastBlocking)
                    {
                        lastBlocking = gcInfo.Index;
                        blockingGc.Add(gcInfo.PauseDurations[0].TotalMilliseconds);
                    }
                }
                if (ms >= 1000) stalls++;
                if (ms >= 250 && slow.Count < 100)
                    slow.Add(new
                    {
                        second = at.TotalSeconds, ms, gcMs = (GC.GetTotalPauseDuration() - gc).TotalMilliseconds,
                        timerMs = (wake - at).TotalMilliseconds, dispatchMs = (elapsed.Elapsed - wake).TotalMilliseconds,
                        switches, selected.Rate, switchSecond = lastSwitch.TotalSeconds,
                        restoring = (bool)Field(selected.Page, "_fullXtermRerenderRunning"),
                        pending = Number(selected.Model, "PendingVisualLineCount")
                    });
            }
        }

        async Task SampleAsync(string stage = "load")
        {
            process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            var probeStart = Stopwatch.GetTimestamp();
            var ids = WebProcessIds(tabs[0].Web);
            var webProbeUiMs = Stopwatch.GetElapsedTime(probeStart).TotalMilliseconds;
            var webProcesses = await Task.Run(() => ReadWebMemory(ids));
            var webProbeMs = Stopwatch.GetElapsedTime(probeStart).TotalMilliseconds;
            var sample = new
            {
                seconds = elapsed.Elapsed.TotalSeconds, switches, timeouts, screenGaps,
                stage, pid = process.Id, visibleWindow = (bool)Get(Get(host, "AppWindow"), "IsVisible"),
                cycles = rotation?.Rounds, reconnects = rotation?.Reopens, rearmed = rotation?.Rearmed,
                oldSessions = rotation?.Tracked, alive = rotation?.Alive,
                allocatedMiB = GC.GetTotalAllocatedBytes(false) / 1048576,
                managedMiB = GC.GetTotalMemory(false) / 1048576.0,
                lastGcCommittedMiB = gc.TotalCommittedBytes / 1048576.0,
                lastGcHeapMiB = gc.HeapSizeBytes / 1048576.0,
                lastGcFragmentedMiB = gc.FragmentedBytes / 1048576.0,
                lastGcLohMiB = gc.GenerationInfo[3].SizeAfterBytes / 1048576.0,
                gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
                cpuSec = (process.TotalProcessorTime - startCpu).TotalSeconds,
                privateMiB = process.PrivateMemorySize64 / 1048576, workingMiB = process.WorkingSet64 / 1048576,
                webMiB = webProcesses.Sum(p => p.PrivateBytes) / 1048576, webProcesses, webProbeUiMs, webProbeMs,
                handles = process.HandleCount,
                beat = beat.Summary(true), select = select.Summary(true), fresh = fresh.Summary(true),
                tabs = tabs.Select(Counters).ToArray()
            };
            await File.AppendAllTextAsync(Path.Combine(folder, "progress.jsonl"), JsonSerializer.Serialize(sample) + "\n");
        }

        await SampleAsync("start");
        foreach (var tab in tabs) await InvokeAsync(tab.Model, "StartMockStressAsync");
        elapsed.Restart();
        var heartbeat = HeartbeatAsync();
        var sampleInterval = reconnect ? 5 : 10;
        double nextSample = sampleInterval, nextSwitch = 1;
        while (elapsed.Elapsed.TotalSeconds < seconds)
        {
            var now = elapsed.Elapsed.TotalSeconds;
            if (now >= nextSample)
            {
                await SampleAsync();
                nextSample += sampleInterval;
            }
            if (rotation is not null && now >= rotation.NextRound && now < seconds - 4)
            {
                await rotation.RunRoundAsync(elapsed, folder);
                continue;
            }
            // Park on one tab for 90 s every ten minutes. Otherwise mix bursts and normal switching.
            if (now < nextSwitch || now % 600 >= 510)
            {
                await Task.Delay(50);
                continue;
            }
            var tab = tabs[switches++ % tabs.Length];
            var target = tab.Generated;
            var visual = Number(tab.Model, "PendingVisualLineCount");
            var maxVisual = Number(tab.Model, "MaxVisualBacklogLineCount");
            var batch = Number(tab.Model, "MaxVisualDispatcherBatchSize");
            var eventLines = Number(tab.Model, "PendingEventUiCount");
            var contextLines = Number(tab.Model, "PendingEventContextUiCount");
            var fullRestore = Number(tab.Model, "FullXtermRerenderRequestCount");
            var fileQueue = Number(tab.Writer, "PendingRequestCount");
            var pending = Number(tab.Model, "SuspendedXtermPendingLineCount");
            var needsSnapshot = (bool)Field(tab.Page, "_xtermNeedsFullRerenderAfterRestore");
            var writes = Number(tab.Model, "XtermAppendBatchCount");
            var gen2Start = GC.CollectionCount(2);
            var allocatedStart = GC.GetTotalAllocatedBytes(false);
            var uiStart = GC.GetAllocatedBytesForCurrentThread();
            var paused = GC.GetTotalPauseDuration();
            var at = elapsed.Elapsed;
            selected = tab;
            lastSwitch = at;
            if (grouped) Call(host, "Select", tab.Page);
            else Call(host, "Cycle", false);
            var selectMs = (elapsed.Elapsed - at).TotalMilliseconds;
            select.Add(selectMs);
            if (Field(host, "_active") != tab.Page) throw new InvalidOperationException("Wrong active tab");
            var burst = now % 60 < 3;
            nextSwitch = now + (burst ? .12 : 2.5);
            if (burst) continue;
            var samples = new List<object>();
            var screen = await WaitForScreenAsync(tab, target, false, samples);
            var freshMs = (elapsed.Elapsed - at).TotalMilliseconds;
            var gcMs = (GC.GetTotalPauseDuration() - paused).TotalMilliseconds;
            fresh.Add(freshMs);
            if (screen.Last < target || screen.Overlay) timeouts++;
            screenGaps += screen.Gaps;
            var transition = new
            {
                now, switches, tab.Rate, target, pending, visual, maxVisual, batch,
                eventLines, contextLines, fullRestore, fileQueue, selectMs, freshMs, screen,
                needsSnapshot, writes, gcMs, samples,
                gen2Collections = GC.CollectionCount(2) - gen2Start,
                allocatedBytes = GC.GetTotalAllocatedBytes(false) - allocatedStart,
                uiAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - uiStart
            };
            await File.AppendAllTextAsync(Path.Combine(folder, "switches.jsonl"), JsonSerializer.Serialize(transition) + "\n");
        }
        stop = true;
        await heartbeat;
        await SampleAsync();
        var duration = elapsed.Elapsed.TotalSeconds;
        foreach (var tab in tabs) await InvokeAsync(tab.Model, "StopMockStressAsync");
        await Task.Delay(1000);
        foreach (var tab in tabs)
        {
            await InvokeAsync(tab.Model, "DisconnectAsync", CancellationToken.None);
            if ((bool)Get(tab.Model, "FileLoggingEnabled")) await InvokeAsync(tab.Model, "ToggleFileLoggingAsync");
            Check(((IList)Call(tab.Model, "ActiveJobs")!).Count == 0, "No active jobs before shutdown");
        }

        if (reconnect) await SampleAsync("disconnected");
        var results = new List<object>();
        var failures = new List<string>();
        foreach (var tab in tabs)
        {
            Call(host, "Select", tab.Page);
            var drain = Stopwatch.StartNew();
            await WaitForScreenAsync(tab, tab.Generated, true);
            var drainMs = drain.Elapsed.TotalMilliseconds;
            var screen = await ReadScreenAsync(tab, int.MaxValue);
            var screenMs = drain.Elapsed.TotalMilliseconds - drainMs;
            var disk = await ScanRetainedLogsAsync(tab);
            var scanMs = drain.Elapsed.TotalMilliseconds - drainMs - screenMs;
            var counters = Counters(tab);
            var calls = await (Windows.Foundation.IAsyncOperation<string>)Call(tab.Web, "ExecuteScriptAsync", "window.layoutCalls")!;
            var layout = JsonSerializer.Deserialize<Dictionary<string, int>>(calls);
            var sampleJson = await (Windows.Foundation.IAsyncOperation<string>)Call(tab.Web, "ExecuteScriptAsync", "window.restoreSamples")!;
            var restores = JsonSerializer.Deserialize<JsonElement>(sampleJson);
            results.Add(new { counters, disk, screen, layout, restores, drainMs, screenMs, scanMs });
            var rows = Number(tab.Writer, "DurableLineCount");
            if (tab.Generated == 0 || disk.Count != tab.Generated || disk.Last != tab.Generated || disk.Gaps != 0 ||
                disk.Rows != rows || rows != Number(tab.Writer, "AcceptedLineCount") ||
                Number(tab.Writer, "PendingRequestCount") != 0) failures.Add($"Tab {results.Count} file");
            if (Errors(tab).Count != 0 || Number(tab.Model, "MockLastParsedSequence") != tab.Generated ||
                Number(tab.Log, "RetainedMemoryBytes") > Number(tab.Log, "RetainedMemoryByteLimit"))
                failures.Add($"Tab {results.Count} pipeline");
            if (!HasRetainedSequence(screen, disk, tab.Generated))
                failures.Add($"Tab {results.Count} terminal");
        }
        if (rotation is not null)
        {
            await SampleAsync("drained");
            await Task.Delay(6000);
            await SampleAsync("idle");
            await Task.Run(ReconnectSoak.CollectAfterLoad);
            await SampleAsync("post-gc");
        }
        if (stalls + timeouts + screenGaps > 0) failures.Add("UI stall, stale terminal or live sequence gap");
        await File.WriteAllTextAsync(Path.Combine(folder, "soak.json"), JsonSerializer.Serialize(new
        {
            grouped, singleCore, duration, switches, timeouts, screenGaps, beat = beat.Summary(), select = select.Summary(),
            cycles = rotation?.Rounds, reconnects = rotation?.Reopens, rearmed = rotation?.Rearmed,
            retired = rotation?.Tracked, alive = rotation?.Alive,
            sampledFullBlockingGc = blockingGc.Summary(),
            fresh = fresh.Summary(), slow, results, failures
        }, new JsonSerializerOptions { WriteIndented = true }));
        await InvokeAsync(host, "ShutdownWindowAsync");
        Check((bool)Field(host, "_allowClose"), "All tabs shut down");
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(", ", failures) + " (see soak.json)");
    }

    // Reconnecting inserts ordinary, unnumbered MOCK samples inside the
    // retained window. Count the actual suffix across all file segments.
    private static Task<Disk> ScanRetainedLogsAsync(SoakTab tab)
    {
        var skip = Math.Max(0, Number(tab.Writer, "DurableLineCount") - Number(tab.Log, "CurrentVisibleLineCount"));
        return Task.Run(() => ScanLogs(tab.Folder, skip));
    }

    private static bool HasRetainedSequence(Screen screen, Disk disk, long generated) =>
        !screen.Busy && screen.Last == generated && screen.Gaps == 0 &&
        screen.Count >= disk.RetainedCount && (disk.RetainedCount == 0 || screen.First <= disk.RetainedFirst);

    private sealed record Disk(int Files, long Rows, long Count, long Last, long Gaps, long Trailing,
        long RetainedFirst, long RetainedCount);
    private static Disk ScanLogs(string folder, long skip = 0)
    {
        // The base file precedes its segments, including after _999.
        var names = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.NumericOrdering);
        var files = Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), names).ToArray();
        long rows = 0, count = 0, last = 0, gaps = 0, trailing = 0;
        long retainedFirst = 0, retainedCount = 0;
        var utf8 = new System.Text.UTF8Encoding(false, true);
        Span<char> expected = stackalloc char[64];
        foreach (var file in files)
        foreach (var line in File.ReadLines(file, utf8))
        {
            rows++;
            trailing++;
            const string prefix = " RX < ";
            var index = line.IndexOf(prefix, StringComparison.Ordinal);
            if (index != 25 || line[0] != '[' || line[24] != ']')
                throw new InvalidDataException($"Invalid RX header at row {rows}.");
            var text = line.AsSpan(index + prefix.Length);
            // The periodic, unnumbered MOCK samples run alongside the stress generator.
            if (text.StartsWith("INFO mock serial sample #", StringComparison.Ordinal) ||
                text.StartsWith("WARN mock threshold reached #", StringComparison.Ordinal) ||
                text.StartsWith("ERROR simulated fault #", StringComparison.Ordinal)) continue;
            var end = text.IndexOf(' ');
            if (end < 6 || !long.TryParse(text[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new InvalidDataException($"Invalid stress sequence at row {rows}.");
            if (n != last + 1) gaps++;
            var body = n % 101 == 0 ? "ERROR simulated fault" : n % 53 == 0 ? "FAULT mock bus fault" :
                n % 17 == 0 ? "WARN mock threshold reached" : "INFO mock serial sample";
            if (!expected.TryWrite(CultureInfo.InvariantCulture, $"{n:D6} {body}", out var written) ||
                !text.SequenceEqual(expected[..written]))
                throw new InvalidDataException($"Mismatched stress payload at row {rows}.");
            trailing = 0;
            if (rows > skip)
            {
                if (retainedCount == 0) retainedFirst = n;
                retainedCount++;
            }
            last = n;
            count++;
        }
        return new(files.Length, rows, count, last, gaps, trailing, retainedFirst, retainedCount);
    }
}

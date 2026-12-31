using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text.Json;

public static partial class StartupHook
{
    // Only the test process receives input. Do not use SendInput, move the
    // desktop pointer or enable a transport. All log files are synthetic.
    private static async Task CheckHexScrollAsync(object host, object window, object model, string path)
    {
        bool wide = Path.GetFileName(path) == "wide.log";
        long length = new FileInfo(path).Length;
        long count = wide ? length / 196640 : length / 487 * 2;
        Check(count > 1024 && !(bool)Get(model, "IsConnected"), "Offline fixture");
        var assembly = model.GetType().Assembly;
        Type Class(string name) => assembly.GetType("SerialMonitor.WinUI." + name)!;
        var rules = (IList)Get(model, "LogRules");
        rules.Clear();
        void Add(string keyword, string color)
        {
            object rule = Activator.CreateInstance(Class("Models.LogRule"))!;
            Set(rule, "Name", keyword);
            Set(rule, "Keyword", keyword);
            Set(rule, "Mode", Enum.ToObject(Class("Models.LogRuleMatchMode"), 1));
            Set(rule, "UseForEvent", true);
            Set(rule, "UseAsViewFilter", true);
            Set(rule, "UseForHighlight", true);
            Set(rule, "ForegroundColor", color);
            rules.Add(rule);
        }
        if (wide) Add("AB CD", "Orange"); // Only the last two bytes match.
        else { Add("01 03 00 00 00 40", "Cyan"); Add("01 03 80", "Green"); }
        var files = Class("Services.LogAnalysis.SavedLogSource").GetMethod("Inspect",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new[] { path }, CancellationToken.None])!;
        var mode = Activator.CreateInstance(Class("Services.LogAnalysis.LogInterpretation"), true, true, 1L, long.MaxValue)!;
        var kind = wide ? null : Enum.ToObject(AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("SerialMonitor.Core.Protocols.ProtocolKind")).First(t => t != null)!, 0);
        Call(Get(host, "AppWindow"), "Resize", new Windows.Graphics.SizeInt32(1220, 820));
        await Task.Delay(700);
        using var process = Process.GetCurrentProcess();
        object Memory()
        {
            // Only at rest, never during the input or render measurement.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            return new { managed = GC.GetTotalMemory(false), working = process.WorkingSet64,
                peak = process.PeakWorkingSet64, privateBytes = process.PrivateMemorySize64 };
        }
        // A pending finalizer may itself need a dispatcher callback.
        // Let WinUI keep pumping while we collect the idle samples.
        var before = await Task.Run(Memory);
        var sw = Stopwatch.StartNew();
        Call(host, "OpenLogAnalysis", window, files, mode, kind);
        var tab = Field(host, "_active");
        await ((Task)Field(tab, "_operation")).WaitAsync(TimeSpan.FromMinutes(8));
        var scanMs = sw.Elapsed.TotalMilliseconds;
        await Task.Delay(400);
        var run = Field(tab, "_run");
        Check((bool)Get(run, "Complete") && (long)Get(tab, "Available") == count &&
            (long)Get(run, "Excluded") == 0, "All rows, no gaps");
        Check((long)Get(Get(run, "Rules"), "Events") == count, "Full-payload HEX matches");
        if (!wide)
        {
            var packets = Get(run, "Packets");
            Check((long)Get(packets, "Count") == count && (long)Get(packets, "Replies") == count / 2 &&
                (long)Get(packets, "CrcErrors") == 0, "All frames, CRCs and pairs");
        }
        var loaded = await Task.Run(Memory);
        var control = Field(tab, "RawRows");
        var view = tab.GetType().GetField("_raw", Members)?.GetValue(tab);
        var commonStart = GC.GetTotalAllocatedBytes(true);
        var jumps = new List<double>();
        // Same entry point and destinations on the old paged build and both
        // continuous implementations. This is separate from the wheel test.
        for (int i = 0; i < 14; i++)
        {
            long target = 1 + (i * 17317L + count * 37 / 100) % count;
            Set(Field(tab, "Target"), "Text", target.ToString());
            sw.Restart();
            Call(tab, "Dispatch", Field(tab, "Go"));
            await ((Task)Field(tab, "_operation")).WaitAsync(TimeSpan.FromSeconds(30));
            jumps.Add(sw.Elapsed.TotalMilliseconds);
            Check((long)Get(tab, "Row") == target, $"Seek #{target}");
            await Task.Delay(40);
        }
        var jumpAllocated = GC.GetTotalAllocatedBytes(true) - commonStart;
        var afterJumps = await Task.Run(Memory);
        var phases = new List<object>();
        var afterRound = new List<object>();
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("SERIAL_TABS_SCROLL_ROUNDS"), out int n)
            ? Math.Clamp(n, 1, 10) : 1;
        async Task ExerciseAsync(object list, object bar, object scroller, string surface)
        {
            FocusGroupControl(list);
            foreach (bool wheel in new[] { true, false })
            {
                Set(bar, "Value", (double)(count / 2));
                await Until(() => (long)Get(scroller, "Top") == count / 2 && Field(scroller, "_reading") == null, "Centered " + surface);
                await Task.Delay(300);
                phases.Add(await MeasureScrollAsync(host, list, bar, scroller, count, wheel, surface));
            }
        }
        if (view != null)
        {
            for (int round = 0; round < rounds; round++)
            {
                await ExerciseAsync(control, Field(tab, "RawScroll"), view, "raw");
                await Task.Delay(400);
                afterRound.Add(await Task.Run(Memory));
            }
        }
        var afterScroll = await Task.Run(Memory);
        long indexBytes = (long)Get(run, "IndexSize");
        int buffered = view == null ? ((IList)Get(control, "ItemsSource")).Count : ((Array)Field(view, "_cache")).Length;
        if (view != null && wide) await CheckScrollStopAsync(tab, view, count);
        if (view != null && !wide)
        {
            var results = Field(tab, "Results");
            async Task Ready()
            {
                await ((Task)Field(tab, "_operation")).WaitAsync(TimeSpan.FromMinutes(3));
                await Task.Delay(160);
            }
            Set(Field(tab, "ToolTabs"), "SelectedItem", Field(tab, "PacketMode"));
            await Ready();
            await ExerciseAsync(results, Field(tab, "ResultScroll"), Field(tab, "_results"), "packets");
            Set(Field(tab, "Query"), "Text", "01 03");
            Call(tab, "Dispatch", Field(tab, "RunSearch"));
            await Ready();
            Check((long)Get(Field(tab, "_search"), "Count") == count, "All request and response rows in search");
            await ExerciseAsync(results, Field(tab, "ResultScroll"), Field(tab, "_results"), "search");
        }
        Check((int)Get(model, "LastTxByteCount") == 0, "No TX");
        await InvokeAsync(host, "CloseTabAsync", tab);
        Check(!((IDictionary)Field(host, "_items")).Contains(tab), "Analysis tab removed");
        if (view != null)
            Check(!(bool)Get(view, "Active") && ((Array)Field(view, "_cache")).Length == 0, "Cache released");
        await Task.Delay(300);
        var closed = await Task.Run(Memory);
        var result = new { count, length, scanMs, indexBytes, buffered, before, loaded, afterJumps, afterScroll, closed,
            jumpAllocated, jumps = ScrollSummary(jumps), afterRound, phases };
        File.WriteAllText(Path.ChangeExtension(Output, ".metrics.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task CheckScrollStopAsync(object tab, object view, long count)
    {
        var bar = Field(tab, "RawScroll");
        var stop = Field(tab, "Stop");
        var ring = Field(tab, "ActivityRing");
        var list = Field(tab, "RawRows");
        var workspace = Field(tab, "Workspace");
        double maxHeight = (double)Get(list, "MaxHeight");
        double TopOf(object element) => ((Windows.Foundation.Point)Call(
            Call(element, "TransformToVisual", workspace)!, "TransformPoint", new Windows.Foundation.Point(0, 0))!).Y;
        (double First, double Height, double Inspector, int Rows) Layout() =>
            (TopOf(Call(list, "ContainerFromIndex", 0)!), (double)Get(list, "ActualHeight"),
             TopOf(Field(tab, "Inspector")), (int)Field(view, "_visible"));
        var reader = view.GetType().GetField("_reader", Members)!;
        var original = reader.GetValue(view);
        Check(!Tree(workspace).Any(node => node.GetType().Name == "ProgressBar"), "No analysis progress bar");
        try
        {
            foreach (bool fail in new[] { false, true })
            {
                long top = (long)Get(view, "Top");
                var before = Layout();
                int attempts = 0;
                var pending = new TaskCompletionSource<object[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                Func<long, int, CancellationToken, Task<object[]>> delay = (_, _, token) =>
                {
                    Interlocked.Increment(ref attempts);
                    return pending.Task.WaitAsync(token);
                };
                reader.SetValue(view, delay.Method.CreateDelegate(reader.FieldType, delay.Target));
                long destination = fail ? count / 4 : count / 2;
                Set(bar, "Value", (double)destination);
                await Until(() => Get(stop, "Visibility").ToString() == "Visible" &&
                    (double)Get(Field(ring, "Arc"), "ActualWidth") > 0, "Inline activity ring shown");
                await Task.Delay(120);
                Check(Layout() == before, "Showing activity keeps the first line and both panes in place");
                // Exercise resize during an outstanding read independently
                // of the indicator, which no longer changes the viewport.
                Set(list, "MaxHeight", before.Height - 64);
                await Until(() => (int)Field(view, "_visible") < before.Rows, "Smaller viewport during read");
                if (fail) pending.SetException(new IOException("Simulated scroll failure"));
                else Press(stop);
                await Until(() => Get(stop, "Visibility").ToString() == "Collapsed" &&
                    Call(Field(ring, "Spin"), "GetCurrentState")!.ToString() == "Stopped", "Activity ring stopped");
                Set(list, "MaxHeight", maxHeight);
                await Until(() => Layout() == before, "Original viewport restored");
                await Task.Delay(400);
                Check(attempts == 1 && Field(view, "_reading") == null && (long)Get(view, "Top") == top &&
                    Get(stop, "Visibility").ToString() == "Collapsed",
                    fail ? "Layout does not retry a failed read" : "Layout does not restart canceled scrolling");
                reader.SetValue(view, original);
                Set(bar, "Value", (double)destination);
                await Until(() => (long)Get(view, "Top") == destination && Field(view, "_reading") == null,
                    "Manual jump retries scrolling");
            }
        }
        finally
        {
            reader.SetValue(view, original);
            Set(list, "MaxHeight", maxHeight);
        }
    }

    private static object ScrollSummary(IEnumerable<double> data)
    {
        var sorted = data.Order().ToArray();
        double Q(double p) => sorted.Length == 0 ? 0 : Math.Round(sorted[(int)Math.Ceiling(sorted.Length * p) - 1], 2);
        return new { n = sorted.Length, median = Q(.5), p95 = Q(.95), p99 = Q(.99), max = Q(1),
            over50 = sorted.Count(v => v > 50), over100 = sorted.Count(v => v > 100), over250 = sorted.Count(v => v > 250) };
    }

    private static async Task<object> MeasureScrollAsync(object host, object list, object bar, object view, long count, bool wheel, string surface)
    {
        var focus = GetFocus();
        GetWindowThreadProcessId(focus, out var pid);
        Check(focus != 0 && pid == Environment.ProcessId, "Owned input target");
        var origin = (Windows.Foundation.Point)Call(Call(list, "TransformToVisual", Field(host, "_layout"))!,
            "TransformPoint", new Windows.Foundation.Point(140, 65))!;
        double scale = (double)Get(Get(list, "XamlRoot"), "RasterizationScale");
        // Post to the WinUI input site, which routes this synthetic wheel
        // position relative to the content root. A screen offset can miss
        // the short inspector lists when Windows cascades test windows.
        var point = new Point((int)(origin.X * scale), (int)(origin.Y * scale));
        int location = (point.Y << 16) | (point.X & 65535);
        var rows = (IList)Get(list, "ItemsSource");
        var wheelLines = (uint)Field(view, "_wheelLines");
        Check(wheelLines > 0, "Vertical wheel enabled in Windows");
        int wheelBurst = (int)Math.Clamp(count / 4 / (wheelLines == uint.MaxValue ? rows.Count : wheelLines), 1, 40);
        while (200 % wheelBurst != 0) wheelBurst--;
        var blockType = Xaml("Controls.TextBlock");
        object Label(int i) => Tree(Call(list, "ContainerFromIndex", i)!).First(blockType.IsInstanceOfType);
        var first = Label(0);
        var last = Label(rows.Count - 1);
        var clock = new Stopwatch();
        var changed = new List<double>();
        var ticks = new List<double>();
        var queue = new List<double>();
        int bad = 0, blank = 0, pending = 0, received = 0, wheelDelta = 0, wheelDistance = 0;
        var mismatches = new List<string>();
        long top = (long)Get(view, "Top"), min = top, max = top;
        double priorTick = 0, priorChange = 0, lastInput = 0;
        Exception? failed = null;
        bool Matches(string value, long rank) => surface switch
        {
            "packets" => value == HexScrollFixture.Timestamp(rank)[11..],
            "search" => value == rank.ToString("N0"),
            _ => value.StartsWith("[" + HexScrollFixture.Timestamp(rank) + "]", StringComparison.Ordinal)
        };
        void Render(object? sender, object args)
        {
            if (failed != null || !clock.IsRunning) return;
            try
            {
                double now = clock.Elapsed.TotalMilliseconds;
                ticks.Add(now - priorTick);
                priorTick = now;
                var current = (long)Get(view, "Top");
                var a = (string)Get(first, "Text");
                var b = (string)Get(last, "Text");
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) { blank++; return; }
                // A binding can still contain the previous coherent range
                // at Rendering. Do not count that callback as a new display.
                bool old = Matches(a, top + 1) && Matches(b, top + rows.Count);
                if (current == top && old) return;
                bool complete = Matches(a, current + 1) && Matches(b, current + rows.Count);
                if (old) pending++;
                else if (!complete)
                {
                    bad++;
                    if (mismatches.Count < 3)
                        mismatches.Add($"prior={top}, current={current}, first={a[..Math.Min(a.Length, 26)]}, last={b[..Math.Min(b.Length, 26)]}");
                }
                for (int i = 0; i < rows.Count; i++)
                {
                    var record = Get(rows[i]!, "Record");
                    if (surface == "packets") record = Get(record, "Value");
                    if ((long)Get(record, "Id") != current + i + 1) bad++;
                }
                if (!complete) return;
                changed.Add(now - priorChange);
                priorChange = now;
                top = current;
                min = Math.Min(top, min);
                max = Math.Max(top, max);
            }
            catch (Exception ex) { failed = ex; }
        }
        var rendering = Xaml("Media.CompositionTarget").GetEvent("Rendering")!;
        EventHandler<object> listener = Render;
        var subscription = listener.Method.CreateDelegate(rendering.EventHandlerType!, listener.Target);
        // Posting a message is not proof that WinUI routed it to the list.
        // Count handled events at the same target as the actual scroll code.
        var wheelEvent = Xaml("UIElement").GetProperty("PointerWheelChangedEvent")!.GetValue(null)!;
        EventHandler<object> observeWheel = (_, args) =>
        {
            try
            {
                var properties = Get(Call(args, "GetCurrentPoint", list)!, "Properties");
                int delta = (int)Get(properties, "MouseWheelDelta");
                wheelDelta += delta;
                wheelDistance += Math.Abs(delta);
                received++;
            }
            catch (Exception ex) { failed = ex; }
        };
        var observer = observeWheel.Method.CreateDelegate(Field(view, "_wheelHandler").GetType(), observeWheel.Target);
        var ui = SynchronizationContext.Current!;
        var allocated = GC.GetTotalAllocatedBytes(true);
        int gen2 = GC.CollectionCount(2);
        const int inputs = 400;
        double settled;
        long wanted = top;
        rendering.AddEventHandler(null, subscription);
        try
        {
            if (wheel) Call(list, "AddHandler", wheelEvent, observer, true);
            clock.Start();
            // A separate producer continues to issue wheel messages during a UI stall.
            await Task.Run(() =>
            {
                for (int i = 0; i < inputs; i++)
                {
                    int phase = i % 80;
                    int step = phase < 40 ? phase + 1 : 79 - phase;
                    long destination = count / 10 + (count * 8 / 10) * step / 40;
                    double issued = clock.Elapsed.TotalMilliseconds;
                    if (wheel)
                    {
                        int delta = i / wheelBurst % 2 == 0 ? -120 : 120;
                        // Refresh the input site's hit target when switching
                        // lists. Neither message moves the desktop pointer.
                        if (!PostMessage(focus, 0x0200, 0, location) ||
                            !PostMessage(focus, 0x020A, unchecked((nuint)(uint)(delta << 16)), location))
                            throw new InvalidOperationException("Wheel delivery failed.");
                    }
                    ui.Post(_ =>
                    {
                        try
                        {
                            queue.Add(clock.Elapsed.TotalMilliseconds - issued);
                            if (!wheel) Set(bar, "Value", (double)destination);
                            lastInput = issued;
                        }
                        catch (Exception ex) { failed = ex; }
                    }, null);
                    Thread.Sleep(8);
                }
            });
            await Until(() => queue.Count == inputs, "No lost UI probes");
            if (wheel)
            {
                // WinUI may combine successive WM_MOUSEWHEEL messages into
                // one routed event. Check the full travel in both directions.
                for (int i = 0; i < 100 && wheelDistance < inputs * 120 && failed == null; i++) await Task.Delay(10);
                if (failed != null) throw failed;
                Check(wheelDistance == inputs * 120 && wheelDelta == 0,
                    $"{surface} received {received} wheel events, travel {wheelDistance}/{inputs * 120}, net {wheelDelta}");
            }
            await Task.Delay(25);
            wanted = (long)Field(view, "_wanted");
            await Until(() => failed != null || top == wanted && Field(view, "_reading") == null, "Final frame arrived");
            if (failed != null) throw failed;
            settled = Math.Max(0, priorChange - lastInput);
        }
        finally
        {
            clock.Stop();
            rendering.RemoveEventHandler(null, subscription);
            if (wheel) Call(list, "RemoveHandler", wheelEvent, observer);
        }
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        var collections = GC.CollectionCount(2) - gen2;
        long expected = wheel ? count / 2 : count / 10;
        Check(wanted == expected, $"{surface} final rank {wanted}, expected {expected}, wheel={wheel}, delta={wheelDelta}");
        Check(ticks.Count > 0 && max > min, $"Observed movement in {surface} via {(wheel ? "wheel" : "thumb")}");
        return new { surface, phase = wheel ? "wheel" : "thumb", inputs, durationMs = clock.Elapsed.TotalMilliseconds,
            renderMs = ScrollSummary(ticks), changeMs = ScrollSummary(changed), queueMs = ScrollSummary(queue),
            settled, silentTailMs = Math.Max(0, lastInput - priorChange), min, max, received, wheelDelta, wheelDistance,
            blank, bad, pending, mismatches, bytes, collections };
    }
}

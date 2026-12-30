using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.Tools;

// Each burst ends in a decoder request and a device ACK. Nothing from the
// next burst is sent before that exchange. Reconstruct this exact stream
// from the saved HEX records irrespective of driver reads and screen groups.
public static partial class StartupHook
{
    private const int SamplesPerBurst = 20;
    private const int IntervalMs = 8;
    private const int SampleSize = 128, QuerySize = 260, ReplySize = 16;
    private static readonly byte[] SampleTag = Convert.FromHexString("FACEDEADBEEF");
    private static readonly byte[] QueryTag = Convert.FromHexString("EBFF0063");
    private static readonly byte[] BoundaryTag = Convert.FromHexString("BAADCAFE");
    private static readonly byte[] ReplyTag = Convert.FromHexString("ACF111E6");

    private static byte[] Frame(int burst, int slot)
    {
        var query = slot == SamplesPerBurst;
        var bytes = new byte[query ? QuerySize : slot < SamplesPerBurst ? SampleSize : ReplySize];
        Array.Fill(bytes, (byte)0xA5);
        (query ? QueryTag : slot < SamplesPerBurst ? SampleTag : ReplyTag).CopyTo(bytes, 0);
        BitConverter.TryWriteBytes(bytes.AsSpan(6), burst);
        bytes[10] = (byte)slot;
        bytes[11] = 0x00;
        bytes[12] = 0xFF;
        if (query)
        {
            // Both patterns appear in both directions. A source mix-up
            // overcounts one of them. The query pattern straddles byte 256.
            SampleTag.CopyTo(bytes, 20);
            BoundaryTag.CopyTo(bytes, 254);
        }
        else if (slot < SamplesPerBurst) BoundaryTag.CopyTo(bytes, 20);
        return bytes;
    }

    private static async Task ExpectAsync(Win32Peer peer, byte[] expected, int burst, int slot, CancellationToken token)
    {
        var actual = await ReadExactly(peer, expected.Length, token);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"Wire mismatch at burst {burst}, slot {slot}.");
    }

    private static async Task RunDeviceAsync(Win32Peer device, int bursts, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        for (int i = 0; i < bursts; i++)
        {
            for (int j = 0; j < SamplesPerBurst; j++)
            {
                long delay = (i * SamplesPerBurst + j) * IntervalMs - elapsed.ElapsedMilliseconds;
                if (delay > 0) await Task.Delay((int)delay, token).ConfigureAwait(false);
                device.Write(Frame(i, j), token);
            }
            await ExpectAsync(device, Frame(i, SamplesPerBurst), i, SamplesPerBurst, token).ConfigureAwait(false);
            device.Write(Frame(i, SamplesPerBurst + 1), token);
        }
    }

    private static async Task RunDecoderAsync(Win32Peer peer, int bursts, CancellationToken token)
    {
        for (int i = 0; i < bursts; i++)
        {
            for (int j = 0; j < SamplesPerBurst; j++)
                await ExpectAsync(peer, Frame(i, j), i, j, token).ConfigureAwait(false);
            peer.Write(Frame(i, SamplesPerBurst), token);
            await ExpectAsync(peer, Frame(i, SamplesPerBurst + 1), i, SamplesPerBurst + 1, token).ConfigureAwait(false);
        }
    }

    private static (long Records, int Regressions) VerifySavedStream(string folder, int bursts)
    {
        int burst = 0, slot = 0, offset = 0;
        long records = 0;
        int regressions = 0;
        string? previous = null;
        var expected = Frame(0, 0);
        foreach (var file in Directory.EnumerateFiles(folder, "*.log", SearchOption.AllDirectories).Order())
        foreach (var line in File.ReadLines(file))
        {
            int payload = line.IndexOf("RX < ", StringComparison.Ordinal);
            if (payload < 0) continue;
            records++;
            // The file writer uses a fixed [yyyy-MM-dd HH:mm:ss.fff] prefix.
            if (previous is not null && string.CompareOrdinal(previous, 0, line, 0, 25) > 0) regressions++;
            previous = line;
            bool external = line.Contains("EXT RX < ", StringComparison.Ordinal);
            var bytes = Convert.FromHexString(line[(payload + 5)..].Replace(" ", ""));
            foreach (var value in bytes)
            {
                if (burst >= bursts || external != (slot == SamplesPerBurst) || value != expected[offset])
                    throw new InvalidDataException($"Log mismatch at record {records}, burst {burst}, slot {slot}, offset {offset}.");
                if (++offset != expected.Length) continue;
                offset = 0;
                if (++slot == SamplesPerBurst + 2) { burst++; slot = 0; }
                expected = Frame(burst, slot);
            }
        }
        if (burst != bursts || slot != 0 || offset != 0) throw new InvalidDataException("Missing log tail.");
        return (records, regressions);
    }

    private static long Number(object value, string name) => Convert.ToInt64(Get(value, name));

    private const int HexHistoryCapacity = 10_000;
    private static async Task<string> StartHexSessionAsync(object model, object window)
    {
        // Use one of the app's normal scrollback options. Opening the settings
        // UI or changing the limit mid-run would invalidate a memory comparison.
        Call(Get(window, "AppWindow"), "Hide");
        var root = Path.GetDirectoryName(Output)!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        await InvokeAsync(model, "SetLogSaveDirectoryFromPickerAsync", folder);
        Set(model, "MaxVisibleLogLines", HexHistoryCapacity);
        SetEnum(model, "SelectedRxDisplayMode", "Hex");
        Set(model, "HexGroupTimeoutMs", 10);
        var rules = (System.Collections.IList)Get(model, "LogRules");
        rules.Clear();
        void Rule(string name, byte[] tag, string source)
        {
            var rule = Activator.CreateInstance(model.GetType().Assembly.GetType("SerialMonitor.WinUI.Models.LogRule")!)!;
            Set(rule, "Name", name);
            Set(rule, "Keyword", Convert.ToHexString(tag));
            Set(rule, "UseForEvent", true);
            Set(rule, "UseForHighlight", true);
            Set(rule, "ForegroundColor", "Red");
            SetEnum(rule, "Mode", "Hex");
            SetEnum(rule, "MatchDirection", source);
            rules.Add(rule);
        }
        Rule("sample", SampleTag, "DeviceRx");
        Rule("query", QueryTag, "ExternalTx");
        Rule("boundary", BoundaryTag, "ExternalTx");
        Rule("ack", ReplyTag, "DeviceRx");
        Rule("wrongSource", ReplyTag, "ExternalTx");
        Call(model, "ApplyLogRuleChangesFromUi", "bridge-soak");
        await InvokeAsync(model, "ToggleFileLoggingAsync");
        await InvokeAsync(model, "ConnectAsync");
        Check((bool)Get(model, "IsConnected") && (bool)Get(model, "FileLoggingActive"), "Device connected and file logging active");
        Set(model, "SelectedBridgePort", Environment.GetEnvironmentVariable("SERIAL_BRIDGE_TEST_APP")!);
        await InvokeAsync(model, "StartBridgeAsync");
        Check((bool)Get(model, "IsBridgeActive") && (bool)Get(model, "IsRawBridgePriorityEnabled"), "Bridge active");
        return folder;
    }

    private static async Task RunHexSoakAsync(object model, object window, Win32Peer device, Win32Peer external, int minutes)
    {
        var folder = await StartHexSessionAsync(model, window);
        var root = Path.GetDirectoryName(Output)!;
        var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
        var detector = Field(model, "_eventDetector");
        var stats = Get(detector, "Statistics");
        var writer = Field(model, "_fileLogWriter");
        var log = Get(model, "Log");
        var processor = Field(model, "_bridgeLogProcessor");
        using var process = Process.GetCurrentProcess();
        int bursts = minutes * 60000 / (SamplesPerBurst * IntervalMs);
        var timer = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(minutes * 66 + 20));
        var token = stop.Token;

        async Task SampleAsync()
        {
            long heap = await Task.Run(() => GC.GetTotalMemory(true), token);
            process.Refresh();
            long browser = 0;
            foreach (var info in (System.Collections.IEnumerable)Call(Get(core, "Environment"), "GetProcessInfos")!)
            {
                try
                {
                    using var child = Process.GetProcessById((int)Number(info, "ProcessId"));
                    browser += child.PrivateMemorySize64;
                }
                catch (ArgumentException) { } // WebView retired a process during sampling.
            }
            var sample = new
            {
                seconds = timer.Elapsed.TotalSeconds, heap, process.PrivateMemorySize64, browser,
                process.HandleCount, threads = process.Threads.Count,
                cap = Number(log, "Capacity"), retainedLines = Number(log, "TotalRetainedLineCount"),
                visible = Number(log, "CurrentVisibleLineCount"), retained = Number(log, "RetainedMemoryBytes"),
                xtermBatches = Number(model, "XtermAppendBatchCount"),
                highlighted = Number(log, "HighlightedLineCount"), events = Number(stats, "Total"),
                pendingUi = Number(model, "PendingVisualLineCount"), pendingEvents = Number(detector, "PendingInputLineCount"),
                pendingBridge = Number(model, "BridgePendingDeviceToVirtualByteCount") + Number(model, "BridgePendingVirtualToDeviceByteCount"),
                rx = Number(model, "BridgeDeviceToVirtualByteCount"), tx = Number(model, "BridgeVirtualToDeviceByteCount"),
                durable = Number(writer, "DurableLineCount"), accepted = Number(writer, "AcceptedLineCount")
            };
            await File.AppendAllTextAsync(Path.Combine(root, "samples.jsonl"), JsonSerializer.Serialize(sample) + "\n", token);
            if (sample.cap != HexHistoryCapacity || sample.retainedLines > HexHistoryCapacity || sample.retained > Number(log, "RetainedMemoryByteLimit"))
                throw new InvalidOperationException("Log retention limit changed or exceeded during HEX soak.");
        }

        await SampleAsync();
        var decoder = Task.Run(() => RunDecoderAsync(external, bursts, token), token);
        var generator = Task.Run(() => RunDeviceAsync(device, bursts, token), token);
        var exchange = Task.WhenAll(generator, decoder);
        try
        {
            // Either peer can fail while its counterpart is waiting for the
            // next frame. Propagate that failure and cancel the other wait.
            while (!generator.IsCompleted && !decoder.IsCompleted)
            {
                var tick = Task.Delay(30000, token);
                if (await Task.WhenAny(generator, decoder, tick) != tick) break;
                token.ThrowIfCancellationRequested();
                await SampleAsync();
            }
            var firstPeer = await Task.WhenAny(generator, decoder);
            await firstPeer;
            await exchange;
            Check(timer.Elapsed.TotalSeconds >= minutes * 60 - 1, "Full traffic duration");
            await Task.Delay(600, token);
            await SampleAsync();
            Check((bool)Get(model, "IsBridgeActive"), "Bridge stayed active");
        }
        finally
        {
            stop.Cancel();
            try { await exchange; } catch { /* The test reports the original failure. */ }
        }
        var rx = Number(model, "BridgeDeviceToVirtualByteCount");
        var tx = Number(model, "BridgeVirtualToDeviceByteCount");
        var highlighted = Number(log, "HighlightedLineCount");
        var xtermBatches = Number(model, "XtermAppendBatchCount");
        await InvokeAsync(model, "StopBridgeAsync");
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);
        var results = new Dictionary<string, long>();
        var snapshot = Call(stats, "Read", -1L)!;
        foreach (var row in (System.Collections.IEnumerable)Get(snapshot, "Rows"))
            results[Get(Get(row, "Rule"), "Name").ToString()!] = Number(row, "Count");
        var errors = new Dictionary<string, long>();
        void Observe(object service, params string[] names)
        {
            foreach (var name in names) errors[name] = Number(service, name);
        }
        Observe(model, "BridgeDroppedByteCount", "BridgePriorityDroppedPipelineByteCount", "BridgeErrorCount",
            "RecordedUiDropCount", "XtermAppendErrorCount", "XtermLayoutErrorCount", "EventContextUiErrorCount");
        Observe(Field(model, "_serialService"),
            "SerialOverrunErrorCount", "SerialRxOverErrorCount", "SerialParityErrorCount", "SerialFrameErrorCount");
        Observe(processor, "DroppedInputChunkCount", "DroppedOutputLineCount", "DecodeErrorCount");
        Observe(detector, "DroppedInputLineCount", "DroppedOutputEventCount", "RuleEvaluationErrorCount", "ErrorCount",
            "ContextCaptureFailedCount", "ContextCaptureOverloadSkippedCount", "ContextCaptureDroppedCount");
        Observe(writer, "DroppedLineCount", "UncertainLineCount", "AbandonedLineCount", "FileErrorCount");
        long accepted = Number(writer, "AcceptedLineCount"), durable = Number(writer, "DurableLineCount");
        var (records, regressions) = await Task.Run(() => VerifySavedStream(folder, bursts));
        var report = new { minutes, bursts, rx, tx, results, capacity = HexHistoryCapacity, highlighted, xtermBatches,
            records, regressions, accepted, durable, errors };
        await File.WriteAllTextAsync(Path.Combine(root, "soak.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Check(rx == (long)bursts * (SamplesPerBurst * SampleSize + ReplySize) && tx == (long)bursts * QuerySize, "Exact byte counters");
        Check(results.Count == 4 && results["sample"] == bursts * SamplesPerBurst &&
            results["ack"] == bursts && results["query"] == bursts && results["boundary"] == bursts, "Exact rule counts and sources");
        Check(highlighted > 0 && xtermBatches > 0, "Highlighting and xterm rendering active");
        Check(records == accepted && accepted == durable, "Exact durable records in order");
        Check(regressions == 0, "Nondecreasing file timestamps");
        Check(errors.Values.All(value => value == 0), "Zero drops or errors");
        Checks.Add("HEX soak complete");
    }
}

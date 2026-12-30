using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.Tools;

public static partial class StartupHook
{
    private static byte[] Query(int id, int size)
    {
        if (size == QuerySize) return Frame(id, SamplesPerBurst);
        var bytes = new byte[8];
        QueryTag.CopyTo(bytes, 0);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), id);
        return bytes;
    }

    private static long Receive(Win32Peer peer, byte[] buffer, byte[] expected, CancellationToken token)
    {
        int used = 0;
        while (used < buffer.Length) used += peer.Read(buffer.AsMemory(used), token);
        var at = Stopwatch.GetTimestamp();
        if (!buffer.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Bridge payload mismatch.");
        return at;
    }

    private static object LatencySummary(double[] milliseconds)
    {
        var sorted = milliseconds.Order().ToArray();
        double Percentile(double fraction) => sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
        return new
        {
            count = sorted.Length, first = milliseconds[0], p50 = Percentile(.50), p95 = Percentile(.95),
            p99 = Percentile(.99), maximum = sorted[^1], overOneMs = sorted.Count(ms => ms > 1), milliseconds
        };
    }

    private static async Task RunHexLatencyAsync(object model, object window, Win32Peer device, Win32Peer external, int samples)
    {
        var folder = await StartHexSessionAsync(model, window);
        int size = Environment.GetEnvironmentVariable("SERIAL_BRIDGE_COMMAND_BYTES") == "8" ? 8 : QuerySize;
        int frames = samples * SamplesPerBurst;
        var frameStarts = new long[frames];
        var commandStarts = new long[samples];
        var sendReturns = new long[samples];
        var pauseStart = new long[samples];
        var pauses = new double[samples];
        var confirmed = new double?[samples];
        var serial = Field(model, "_serialService");
        var port = Get(Field(serial, "_currentReceiveSession"), "Port");
        long writtenAtStart = Number(serial, "WrittenByteCount");
        var rx = new double[frames];
        var tx = new double[samples];
        int resyncs = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20 + samples * .4));
        var token = stop.Token;

        // Three independent workers. The producer never waits for a command
        // or reply. A late timer must not replay seconds of traffic at once.
        void Produce()
        {
            var next = Stopwatch.GetTimestamp();
            var interval = Stopwatch.Frequency * IntervalMs / 1000;
            for (int i = 0; i < frames; i++)
            {
                var data = Frame(i / SamplesPerBurst, i % SamplesPerBurst);
                var remaining = next - Stopwatch.GetTimestamp();
                if (remaining > 0) token.WaitHandle.WaitOne(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
                var now = Stopwatch.GetTimestamp();
                if (now - next >= 2 * interval) { next = now; resyncs++; }
                next += interval;
                Volatile.Write(ref frameStarts[i], now);
                device.Write(data, token);
            }
        }

        void Decode()
        {
            var buffer = new byte[SampleSize];
            for (int i = 0; i < frames; i++)
            {
                var sample = Frame(i / SamplesPerBurst, i % SamplesPerBurst);
                var at = Receive(external, buffer, sample, token);
                rx[i] = Stopwatch.GetElapsedTime(Volatile.Read(ref frameStarts[i]), at).TotalMilliseconds;
                if (i % SamplesPerBurst != SamplesPerBurst / 2) continue;
                int id = i / SamplesPerBurst;
                var command = Query(id, size);
                pauseStart[id] = GC.GetTotalPauseDuration().Ticks;
                Volatile.Write(ref commandStarts[id], Stopwatch.GetTimestamp());
                external.Write(command, token);
                sendReturns[id] = Stopwatch.GetTimestamp();
            }
        }

        void ReceiveCommands()
        {
            var buffer = new byte[size];
            for (int i = 0; i < samples; i++)
            {
                var at = Receive(device, buffer, Query(i, size), token);
                var start = Volatile.Read(ref commandStarts[i]);
                tx[i] = Stopwatch.GetElapsedTime(start, at).TotalMilliseconds;
                var pauseEnd = GC.GetTotalPauseDuration().Ticks;
                pauses[i] = TimeSpan.FromTicks(pauseEnd - pauseStart[i]).TotalMilliseconds;
                // The peer can read before the writer publishes completion.
                // Do not wait for it, or attribute the next TX to this sample.
                long written = Number(serial, "WrittenByteCount") - writtenAtStart;
                long done = Number(port, "LastWriteCompletedTimestamp");
                if (written == (long)(i + 1) * size && done >= start && done <= at &&
                    (i + 1 == samples || Volatile.Read(ref commandStarts[i + 1]) == 0))
                    confirmed[i] = Stopwatch.GetElapsedTime(start, done).TotalMilliseconds;
            }
        }

        Task Worker(Action work) => Task.Factory.StartNew(() =>
        {
            try { work(); }
            catch { stop.Cancel(); throw; }
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.WhenAll(Worker(ReceiveCommands), Worker(Decode), Worker(Produce));
        await Task.Delay(300, token);
        Check(Number(model, "BridgeDeviceToVirtualByteCount") == (long)frames * SampleSize &&
            Number(model, "BridgeVirtualToDeviceByteCount") == (long)samples * size, "Exact HEX traffic counters");
        await InvokeAsync(model, "StopBridgeAsync");
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);
        var detector = Field(model, "_eventDetector");
        var writer = Field(model, "_fileLogWriter");
        var events = Number(Get(detector, "Statistics"), "Total");
        Check(events == frames + samples * (size == QuerySize ? 2 : 1), "Exact event count");
        Check(Number(model, "BridgeDroppedByteCount") == 0 && Number(model, "BridgeErrorCount") == 0 &&
            Number(model, "BridgePriorityDroppedPipelineByteCount") == 0 && Number(detector, "DroppedInputLineCount") == 0 &&
            Number(model, "RecordedUiDropCount") == 0 && Number(model, "XtermAppendErrorCount") == 0, "No bridge or UI loss");
        long rows = await Task.Run(() => VerifyLatencyLogs(folder, samples, size), token);
        Check(rows == Number(writer, "AcceptedLineCount") && rows == Number(writer, "DurableLineCount") &&
            Number(writer, "DroppedLineCount") == 0 && Number(writer, "UncertainLineCount") == 0, "All records durable");
        var report = new
        {
            baud = Baud, commandBytes = size, frames, samples, events, rows, resyncs,
            deviceToExternal = LatencySummary(rx), externalToDevice = LatencySummary(tx),
            // These observations overlap. They are not additive stage costs.
            commands = Enumerable.Range(0, samples).Select(i => new
            {
                sequence = i, roundMs = tx[i], gcPauseMs = pauses[i],
                senderReturnMs = Stopwatch.GetElapsedTime(commandStarts[i], sendReturns[i]).TotalMilliseconds,
                deviceWriteConfirmedMs = confirmed[i]
            })
        };
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, "latency.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), token);
        Checks.Add("HEX latency complete");
    }

    // A request may interrupt a frame group at any offset. Verify the two
    // byte streams independently without assuming a packet per driver read.
    private static long VerifyLatencyLogs(string folder, int samples, int size)
    {
        int rx = 0, tx = 0;
        long rows = 0;
        byte[] sample = [], command = [];
        foreach (var file in Directory.EnumerateFiles(folder, "*.log", SearchOption.AllDirectories).Order())
        foreach (var line in File.ReadLines(file))
        {
            int start = line.IndexOf("RX < ", StringComparison.Ordinal);
            if (start < 0) continue;
            rows++;
            bool external = line.Contains("EXT RX < ", StringComparison.Ordinal);
            foreach (byte b in Convert.FromHexString(line[(start + 5)..].Replace(" ", "")))
            {
                int pos = external ? tx++ : rx++;
                int length = external ? size : SampleSize;
                if (pos % length == 0)
                {
                    int i = pos / length;
                    if (external) command = Query(i, size);
                    else sample = Frame(i / SamplesPerBurst, i % SamplesPerBurst);
                }
                if (b != (external ? command : sample)[pos % length])
                    throw new InvalidDataException($"Log payload mismatch at row {rows}, byte {pos}.");
            }
        }
        if (rx != samples * SamplesPerBurst * SampleSize || tx != samples * size)
            throw new InvalidDataException("Wrong HEX byte totals on disk.");
        return rows;
    }
}

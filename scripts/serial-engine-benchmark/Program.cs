using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using SerialMonitor.Tools;

internal sealed record Workload(string Name, int Baud, int Size, int Rate, int Count, int PauseMs = 0)
{
    internal const int WarmCount = 512;
    internal const int SaturationSeconds = 4;
    internal Workload Warmup => this with { Size = Math.Min(Size, 128), Count = WarmCount, Rate = 1000 };
    internal int Seconds => Rate > 0 ? Count / Rate : 0;

    internal byte[] Frame()
    {
        var buffer = new byte[Size];
        new Random(1234).NextBytes(buffer);
        return buffer;
    }
}

internal static class Program
{
    private static readonly Workload[] Cases =
    [
        new("115200", 115200, 64, 180, 1800),
        new("921600", 921600, 128, 720, 7200),
        // With no rate limit, cap both duration and timestamp storage.
        new("burst", 921600, 4096, 1024, 128),
        new("bulk", 921600, 4096, 0, 500000),
        new("stall", 921600, 4096, 0, 500000, 1500)
    ];

    private static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        if (args is ["--tx-pair0"])
        {
            using var txLease = await Com0ComTestLease.AcquireAsync(cancel.Token, Console.Error.WriteLine);
            await TxProbe.RunAsync(cancel.Token);
            return 0;
        }
        if (args is ["--receive", var name])
        {
            using var receiverLease = Com0ComTestLease.JoinReceiver();
            SourcePort.CheckPair();
            cancel.CancelAfter(TimeSpan.FromSeconds(45));
            await new Receiver(Cases.Single(w => w.Name == name)).RunAsync(cancel.Token);
            return 0;
        }
        if (args is not ["--com0com", var repeats, var output, ..] ||
            !int.TryParse(repeats, out var runs) || runs is < 1 or > 20 ||
            args.Skip(3).Any(arg => !Cases.Any(w => w.Name == arg)))
        {
            Console.Error.WriteLine("Use --com0com REPEATS NEW_DIRECTORY [115200 921600 burst bulk stall] or --tx-pair0");
            return 2;
        }
        if (Directory.Exists(output)) throw new IOException("Choose a new output directory.");
        using var lease = await Com0ComTestLease.AcquireAsync(cancel.Token, Console.Error.WriteLine);
        Directory.CreateDirectory(output);
        Console.WriteLine($"OS {Environment.OSVersion} / {RuntimeInformation.FrameworkDescription} / {Environment.ProcessorCount} logical CPUs / {Stopwatch.Frequency} Hz");
        var valid = true;
        foreach (var test in Cases.Where(w => args.Length == 3 || args.Skip(3).Contains(w.Name)))
        for (int i = 0; i < runs; i++)
        {
            cancel.Token.ThrowIfCancellationRequested();
            SourcePort.CheckPair();
            string id = $"{test.Name}-{i + 1}-Win32";
            Console.Write($"{DateTimeOffset.Now:T} {id} ");
            try { valid &= await RunAsync(test, Path.Combine(output, id), lease, cancel.Token); }
            catch (IOException ex)
            {
                valid = false;
                await File.WriteAllTextAsync(Path.Combine(output, id + ".error.txt"), ex.ToString(), cancel.Token);
                Console.WriteLine($"incomplete: {ex.Message}");
            }
        }
        return valid ? 0 : 1;
    }

    private static async Task<bool> RunAsync(Workload test, string path, Com0ComTestLease lease, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        using var source = new SourcePort(test.Baud);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
            ArgumentList = { "--receive", test.Name }
        };
        lease.InviteReceiver(start);
        using var child = Process.Start(start) ?? throw new IOException("Could not start receiver.");
        try
        {
            var frame = test.Frame();
            var sent = new long[test.Count];
            var returned = new long[test.Count];
            if (await child.StandardOutput.ReadLineAsync(token) != "warm") throw new IOException("Receiver failed to open.");
            int warmed = source.Send(test.Warmup.Frame(), 1000, new long[Workload.WarmCount], new long[Workload.WarmCount], token);
            if (warmed != Workload.WarmCount * test.Warmup.Size)
                throw new IOException($"Source stopped at {warmed} bytes in warmup.");
            if (await child.StandardOutput.ReadLineAsync(token) != "ready") throw new IOException("Receiver failed warmup.");
            var host = HostTime();
            int accepted = source.Send(frame, test.Rate, sent, returned, token);
            var end = HostTime();
            var line = await child.StandardOutput.ReadLineAsync(token);
            await child.WaitForExitAsync(token);
            if (child.ExitCode != 0 || line is null) throw new IOException("Receiver failed.");
            var result = JsonSerializer.Deserialize<Measurement>(line)!;
            int attempts = Array.IndexOf(returned, 0L);
            if (attempts < 0) attempts = test.Count;
            int expected = test.Size * (test.Rate == 0 ? attempts : test.Count);
            var intact = accepted == expected && result.Bytes == expected && result.ServiceBytes == expected &&
                result.MismatchedFrames == 0 && result.Overruns == 0 && result.Framing == 0 && result.Parity == 0;
            double duration = Micros(sent[0], returned[attempts - 1]) / 1e6;
            double cpu = result.CpuMs / (result.Seconds * 10);
            var deliver = intact ? Stats(sent[..attempts], result.Delivered) : null;
            var native = intact ? Stats(sent[..attempts], result.Native) : null;
            var write = Stats(sent[..attempts], returned[..attempts]);
            double hostCpu = 100d * (end.Busy - host.Busy) / Math.Max(1, end.Total - host.Total);
            var summary = new
            {
                test, engine = "Win32", expected, accepted, intact, result.Bytes, result.ServiceBytes,
                result.MismatchedFrames, result.Chunks, result.Overruns, result.Warnings, result.Framing, result.Parity,
                result.OpenMs, result.Seconds, result.CpuMs, result.Cycles, cpuOneCore = cpu, hostCpu,
                result.PrivateStart, result.PrivateEnd, result.WorkingSet, result.PeakWorkingSet,
                result.HeapStart, result.HeapEnd, result.Allocated, result.Collections,
                sourceSeconds = duration, receiverMiBs = result.Bytes / 1048576d / result.Seconds,
                writeUs = write, nativeUs = native, channelUs = deliver, frequency = Stopwatch.Frequency
            };
            await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), token);
            using var file = File.Create(path + ".csv.gz");
            using var gzip = new GZipStream(file, CompressionLevel.Fastest);
            using var writer = new StreamWriter(gzip);
            writer.WriteLine("sequence,write_start_ticks,write_return_ticks,read_complete_ticks,channel_ticks");
            for (int i = 0; i < attempts; i++)
                writer.WriteLine($"{i},{sent[i]},{returned[i]},{result.Native.ElementAtOrDefault(i)},{result.Delivered.ElementAtOrDefault(i)}");
            Console.WriteLine($"RX/TX/target {result.Bytes}/{accepted}/{expected} valid={intact} CPU {cpu:F2}% private {result.PrivateEnd / 1048576d:F1} MiB p50/p99 {deliver?.P50:F1}/{deliver?.P99:F1} us");
            return intact;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    private sealed record Distribution(double P50, double P95, double P99, double Max);
    private static double Micros(long start, long end) => (end - start) * 1e6 / Stopwatch.Frequency;

    private static Distribution Stats(long[] start, long[] end)
    {
        var values = start.Zip(end, Micros).Order().ToArray();
        if (values[0] < 0) throw new InvalidDataException("Negative latency. Check clock and stream alignment.");
        double At(int p) => values[(int)Math.Ceiling(p * values.Length / 100d) - 1];
        return new(At(50), At(95), At(99), values[^1]);
    }

    private static (long Busy, long Total) HostTime()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) throw new System.ComponentModel.Win32Exception();
        return (kernel + user - idle, kernel + user);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}

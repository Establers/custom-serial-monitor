using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

internal static class BootGuideCheck
{
    private const int Baud = 115200;
    private const int MaxWindowBytes = 65536;
    private sealed record Image(string Version, string BuildId, string Sha256, byte[] Guide);
    private sealed record Window(string Name, byte[] Tx, byte[]? Expected, int Milliseconds = 250, bool Reopen = false);

    // Preserve the Windows PowerShell 5.1 timestamps in archived wire reports.
    private static string WireTime() => $"/Date({DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})/";

    private static bool IsMappedNonEmulator(string port)
    {
        using var ports = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        return ports != null && ports.GetValueNames().Any(key =>
            !key.StartsWith(@"\Device\com0com", StringComparison.OrdinalIgnoreCase) &&
            port.Equals(ports.GetValue(key) as string, StringComparison.OrdinalIgnoreCase));
    }

    private static Image LoadImage(string directory)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
        var root = manifest.RootElement;
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, "serial-lab.bin"))));
        if (root.GetProperty("board").GetString() != "NUCLEO-F103RB" ||
            root.GetProperty("baudRate").GetInt32() != Baud ||
            !hash.Equals(root.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected board/baud or manifest image hash.");

        var version = root.GetProperty("firmwareVersion").GetString();
        var buildId = root.GetProperty("buildId").GetString();
        var guide = File.ReadAllBytes(Path.Combine(directory, "boot-guide.bin"));
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(buildId) ||
            guide.Length is 0 or > 1536 ||
            !new UTF8Encoding(false, true).GetString(guide).Contains($"FW={version} BUILD={buildId}\r\n"))
            throw new InvalidDataException("Invalid expected boot guide.");
        return new(version, buildId, hash, guide);
    }

    private static IEnumerable<Window> Windows(Image image)
    {
        static byte[] Line(string text) => Encoding.ASCII.GetBytes(text + "\r\n");
        static Window Text(string name, string tx, string rx) => new(name, Line(tx), Line(rx));

        // A guide may already be in flight at first open. Only this observation is unscored.
        yield return new("initial-observation", [], null, 600);
        yield return Text("build-identity", "BUILD?", $"BUILD version={image.Version} protocol=1 id={image.BuildId}");
        yield return Text("board-identity", "ID?", "ID NUCLEO-F103RB STM32F103RB SERIAL-LAB/1");
        yield return Text("initial-rtu", "RTU", "OK RTU");
        yield return new("reconnect-no-guide", [], [], 800, Reopen: true);
        for (int round = 1; round <= 2; round++)
        {
            string name = $"round-{round}-";
            yield return Text(name + "lab", "LAB", "OK LAB");
            yield return new(name + "reset-guide", Line("RESET CONFIRM"), [.. Line("OK RESET"), .. image.Guide], 2000);
            yield return new(name + "no-periodic-guide", [], [], 1100);
            yield return new(name + "rtu-read", [1, 3, 0, 0, 0, 2, 196, 11], [1, 3, 4, 0, 250, 0, 100, 219, 233]);
            yield return Text(name + "soft-lab", "LAB", "OK LAB");
            yield return Text(name + "soft-reset", "RTU RESET", "OK RTU RESET");
            yield return Text(name + "soft-status", "RTU STATUS?", "RTU reads=0 writes=0 led=0 fault=NONE delay_ms=0 pending=0");
            yield return Text(name + "soft-rtu", "RTU", "OK RTU");
        }
        yield return new("final-quiet", [], [], 800);
    }

    public static async Task RunAsync(string port, string build, string evidence, CancellationToken token)
    {
        if (!Regex.IsMatch(port, @"\ACOM[1-9][0-9]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("Expected a COM port.");
        var image = LoadImage(build);
        if (Path.Exists(evidence))
            throw new IOException("Use a new evidence directory. Previous evidence is preserved.");
        Directory.CreateDirectory(evidence);
        using var report = new FileStream(Path.Combine(evidence, "report.json"), FileMode.CreateNew, FileAccess.Write);

        var wire = new List<object>();
        var passedExchanges = new List<string>();
        string? error = null;
        bool hardware = false;
        try
        {
            await using var serial = new SerialService();
            var settings = new SerialSettings
            {
                PortName = port, BaudRate = Baud, DataBits = 8, Parity = SerialParityMode.None,
                StopBits = SerialStopBitsMode.One, Handshake = SerialHandshakeMode.None,
                DtrEnable = false, RtsEnable = false, RtsToggleOnTransmit = false
            };
            async Task OpenAsync()
            {
                await serial.ConnectAsync(settings, new SerialReceiveOptions { UseNativeIdleTimeout = false }, token);
                if (serial.AppliedConfiguration != SerialPortConfiguration.FromSettings(settings))
                    throw new IOException("Unexpected active port configuration.");
            }

            await OpenAsync();
            hardware = IsMappedNonEmulator(port);

            foreach (var window in Windows(image))
            {
                if (window.Reopen)
                {
                    await serial.DisconnectAsync(token);
                    await OpenAsync();
                    hardware &= IsMappedNonEmulator(port);
                }
                var startedAt = WireTime();
                using var rx = new MemoryStream();
                byte[] actual;
                try
                {
                    await ObserveAsync(serial, window, rx, token);
                }
                finally
                {
                    actual = rx.ToArray();
                    wire.Add(new { name = window.Name, startedAt, endedAt = WireTime(),
                        txHex = Convert.ToHexString(window.Tx), rxHex = Convert.ToHexString(actual) });
                    File.WriteAllBytes(Path.Combine(evidence, window.Name + ".tx.bin"), window.Tx);
                    File.WriteAllBytes(Path.Combine(evidence, window.Name + ".rx.bin"), actual);
                }

                if (window.Expected is null) continue;
                if (!actual.AsSpan().SequenceEqual(window.Expected))
                    throw new InvalidDataException($"Unexpected complete RX: {window.Name}. Inspect raw evidence. No TX retry.");
                passedExchanges.Add(window.Name);
                Console.WriteLine($"PASS {window.Name} ({actual.Length} RX bytes)");
            }
            if (passedExchanges.Count != 21) throw new InvalidDataException("Incomplete boot guide verification.");
        }
        catch (Exception ex)
        {
            error = ex.ToString();
            throw;
        }
        finally
        {
            bool passed = error is null && passedExchanges.Count == 21;
            JsonSerializer.Serialize(report, new
            {
                passed, hardwareVerified = passed && hardware, port, baud = Baud, format = "8N1 / no handshake",
                firmwareVersion = image.Version, buildId = image.BuildId, binarySha256 = image.Sha256,
                guideBytes = image.Guide.Length, realResetCountExpected = 2, passedExchanges, error,
                scope = "Direct UART, exact whole UTF-8 guide and RTU bytes; no GUI rendering or physical button actuation; no TX retry",
                finalState = passed ? "RAM/counters reset; LED off; quiet RTU; port closed" : "Inspect evidence; no automatic recovery",
                wire
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static async Task ObserveAsync(SerialService serial, Window window, MemoryStream rx, CancellationToken token)
    {
        if (window.Tx.Length != 0)
        {
            using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
            write.CancelAfter(1000);
            await serial.SendBytesAsync(window.Tx, "", write.Token);
        }

        // A reconnect replaces the channel. Consume the entire window, even after
        // a matching prefix, so late bytes and repeated guides fail verification.
        var reader = serial.ReceivedBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(window.Milliseconds);
        try
        {
            while (true)
            {
                using var chunk = await reader.ReadAsync(timeout.Token);
                int available = MaxWindowBytes - (int)rx.Length;
                rx.Write(chunk.Memory.Span[..Math.Min(chunk.Length, available)]);
                if (chunk.Length > available)
                    throw new InvalidDataException("RX evidence budget exceeded. No command is retried.");
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // The observation interval elapsed normally.
        }
        token.ThrowIfCancellationRequested();
        if (!serial.IsConnected || serial.LastError != null)
            throw new IOException(serial.LastError ?? "Serial port disconnected.");
        if (serial.SerialFrameErrorCount + serial.SerialParityErrorCount +
            serial.SerialOverrunErrorCount + serial.SerialRxOverErrorCount != 0)
            throw new IOException("Serial line error: " + serial.LastSerialErrorSummary);
    }
}

using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using Windows.Devices.Enumeration;
using Windows.Devices.SerialCommunication;

if (args is ["offline"])
{
    LabProtocol.SelfTest();
    HexTiming.SelfTest();
    return 0;
}
if (args is not (["live", _, _, _] or ["live", _, _, _, "idle" or "rollback" or "rates"]) ||
    !int.TryParse(args[2], out int seconds) || seconds is < 1 or > 259200)
{
    Console.Error.WriteLine("offline | live PORT SECONDS(1..259200) NEW_EVIDENCE_DIRECTORY [idle|rollback|rates]");
    return 2;
}

AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
string port = args[1].ToUpperInvariant(), output = Path.GetFullPath(args[3]);
if (Directory.Exists(output)) throw new IOException("Use a new evidence directory.");
Directory.CreateDirectory(output);
using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 90));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
var token = cancel.Token;
var mode = args.Length == 5 ? args[4] : "immediate";
using var process = Process.GetCurrentProcess();
await using var raw = new FileStream(Path.Combine(output, "rx.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, true);
await using var log = new StreamWriter(Path.Combine(output, "wire.jsonl"), false) { AutoFlush = true };
await using var metrics = new StreamWriter(Path.Combine(output, "progress.jsonl"), false) { AutoFlush = true };
await using var service = new SerialService();
var options = new SerialReceiveOptions { UseNativeIdleTimeout = mode is "idle" or "rates", IdleTimeoutMs = 40 };
var settings = new SerialSettings { PortName = port, BaudRate = 115200 };
await using var hex = options.UseNativeIdleTimeout ? new HexVerifier() : null;
var elapsed = new Stopwatch();
LabSession? session = null;
Guid runId = Guid.NewGuid();

async Task SampleAsync(string state, string? error = null)
{
    process.Refresh();
    var line = JsonSerializer.Serialize(new
    {
        at = DateTimeOffset.UtcNow, runId, mode, state, error, port, seconds, pid = process.Id, baud = settings.BaudRate,
        generation = service.ReceiveSessionGeneration,
        engine = typeof(SerialService).Assembly.ManifestModule.ModuleVersionId,
        nativeIdleMs = options.UseNativeIdleTimeout ? options.IdleTimeoutMs : 0,
        elapsed = elapsed.Elapsed.TotalSeconds, session?.Batches, session?.Frames, session?.MaxDeliveryGapMs,
        session?.MaxHexGapMs, session?.IdleMarks, session?.EarlyIdleMarks, session?.RateChecks, hex?.Groups,
        session?.HexTiming,
        raw = raw.Position, service.ReceivedByteCount, service.ReceivedChunkCount, service.WrittenByteCount,
        service.SerialOverrunErrorCount, service.SerialFrameErrorCount, service.SerialParityErrorCount,
        service.SerialRxOverErrorCount, service.SerialLineErrorBoundarySuppressionCount,
        service.ConnectionErrorCount, service.LastSerialErrorSummary, service.LastError,
        process.HandleCount, threads = process.Threads.Count, process.PrivateMemorySize64, process.WorkingSet64,
        cpuMs = process.TotalProcessorTime.TotalMilliseconds, heap = GC.GetTotalMemory(false),
        allocated = GC.GetTotalAllocatedBytes(), gen2 = GC.CollectionCount(2)
    });
    await metrics.WriteLineAsync(line);
    if (state != "running") Console.WriteLine(line);
}

try
{
    await SampleAsync("starting");
    const string portProperty = "System.DeviceInterface.Serial.PortName";
    var devices = await DeviceInformation.FindAllAsync(
        SerialDevice.GetDeviceSelectorFromUsbVidPid(0x0483, 0x374B), new[] { portProperty }).AsTask(token);
    if (devices.Count(d => string.Equals(d.Properties.GetValueOrDefault(portProperty) as string, port, StringComparison.OrdinalIgnoreCase)) != 1)
        throw new InvalidOperationException($"Expected one ST-LINK VCP (0483:374B) at {port}.");
    if (!(await service.GetAvailablePortsAsync(token)).Contains(port, StringComparer.OrdinalIgnoreCase))
        throw new InvalidOperationException($"SerialService did not discover {port}.");
    await service.ConnectAsync(settings, options, token);
    if (service.AppliedConfiguration != SerialPortConfiguration.FromSettings(settings) ||
        service.UsesNativeReceiveIdleTimeout != options.UseNativeIdleTimeout || service.AppliedBaudRate != 115200 ||
        service.AppliedReceiveIdleTimeoutMs != (options.UseNativeIdleTimeout ? options.IdleTimeoutMs : 0))
        throw new IOException("Unexpected active port configuration.");
    if (hex != null) await hex.StartAsync(settings, options.IdleTimeoutMs, token);
    session = new LabSession(service, raw, log, hex, token);
    await session.CheckQuietAsync();
    var status = await session.IdentifyAsync();
    await session.CheckQuietAsync();
    await SampleAsync("identified");
    if (mode == "rollback")
        await session.CheckXonRollbackAsync();
    if (mode == "rates")
        status = await session.CheckRatesAsync(status);
    elapsed.Start();
    var checkpoint = DateTimeOffset.UtcNow;
    var verified = TimeSpan.Zero;
    void CheckContinuity()
    {
        var gap = DateTimeOffset.UtcNow - checkpoint;
        if (gap < TimeSpan.Zero || gap.TotalSeconds > 45 || (elapsed.Elapsed - verified).TotalSeconds > 45)
            throw new TimeoutException($"Discontinuity since {checkpoint:O}. Check host sleep or clock changes.");
    }
    while (verified.TotalSeconds < seconds && !File.Exists(Path.Combine(output, "stop")))
    {
        CheckContinuity();
        // About 268 frames/s on 115200 8N1. Allow time for the echo and status.
        int count = Math.Clamp((int)Math.Ceiling((seconds - elapsed.Elapsed.TotalSeconds) * 260), 1, LabProtocol.BatchSize);
        status = await session.BatchAsync(count, status);
        await session.CheckQuietAsync();
        // A suspended host must not turn a short trace into an overnight pass.
        CheckContinuity();
        checkpoint = DateTimeOffset.UtcNow;
        verified = elapsed.Elapsed;
        await SampleAsync("running");
    }
    CheckContinuity();
    elapsed.Stop();
    await session.QueryAsync("RTU", "OK RTU");
    await session.CheckQuietAsync();
    await service.DisconnectAsync(token);
    session.CheckClosed();
    if (hex != null) await hex.CompleteAsync(raw.Position, token);
    CheckContinuity();
    // Time spent recording the last sample or draining the driver is not traffic.
    bool complete = verified.TotalSeconds >= seconds && session.Batches > 0;
    await SampleAsync(complete ? "passed" : "stopped");
    return complete ? 0 : 3;
}
catch (Exception ex)
{
    await SampleAsync("failed", ex.ToString());
    return 1;
}

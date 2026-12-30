using System.Reflection;
using System.Text;
using System.Text.Json;
using SerialMonitor.Tools;
using Windows.Foundation;

// Runs the real WinUI bridge and renderer against two explicitly selected virtual
// COM pairs. Never saves the shared profile or connects to a hardware device.
public static partial class StartupHook
{
    private static int SoakMinutes => int.TryParse(Environment.GetEnvironmentVariable("SERIAL_BRIDGE_HEX_MINUTES"),
        out var minutes) ? minutes : 0;
    private static int LatencySamples => int.TryParse(Environment.GetEnvironmentVariable("SERIAL_BRIDGE_LATENCY_SAMPLES"),
        out var samples) ? samples : 0;
    private static int Baud => SoakMinutes > 0 || LatencySamples > 0 ? 921600 : 115200;
    private static string Output => Environment.GetEnvironmentVariable("SERIAL_BRIDGE_TEST_RESULT")!;
    private static readonly List<string> Checks = new();
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static object Field(object target, string name) => target.GetType().GetField(name, Members)!.GetValue(target)!;
    private static object Get(object target, string name) => target.GetType().GetProperty(name, Members)!.GetValue(target)!;
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static void SetEnum(object target, string name, string value) =>
        Set(target, name, Enum.Parse(target.GetType().GetProperty(name)!.PropertyType, value));
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethods(Members)
        .Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);
    private static Task InvokeAsync(object target, string name, params object?[] args) => (Task)Call(target, name, args)!;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Checks.Add(name);
    }

    public static void Initialize()
    {
        AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
        _ = Task.Run(AttachAsync);
    }

    private static async Task AttachAsync()
    {
        try
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                var type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Microsoft.UI.Xaml.Application")).FirstOrDefault(t => t is not null);
                var app = type?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var window = app?.GetType().GetField("_window", Members)?.GetValue(app);
                if (window is not null)
                {
                    var queue = Get(window, "DispatcherQueue");
                    var enqueue = queue.GetType().GetMethods().Single(m => m.Name == "TryEnqueue" && m.GetParameters().Length == 1);
                    Action callback = () => _ = RunAsync(window);
                    enqueue.Invoke(queue, [Delegate.CreateDelegate(enqueue.GetParameters()[0].ParameterType, callback.Target, callback.Method)]);
                    return;
                }
                await Task.Delay(100);
            }
            throw new TimeoutException("Application did not start");
        }
        catch (Exception error) { Finish(error); }
    }

    private static void Finish(Exception? error = null)
    {
        File.WriteAllText(Output, JsonSerializer.Serialize(new { checks = Checks, error = error?.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
        // Avoid persisting any of this test process's in-memory UI selections.
        Environment.Exit(error is null ? 0 : 2);
    }

    private static async Task<string> Screen(object core) => JsonSerializer.Deserialize<string>(await
        ((IAsyncOperation<string>)Call(core, "ExecuteScriptAsync",
            "(() => { const b = terminal.buffer.active; return Array.from({length:b.length}, (_,i) => b.getLine(i)?.translateToString(true) || '').join('\\n'); })()")!).AsTask())!;

    private static async Task WaitForScreen(object core, string expected, int attempts = 50)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var text = await Screen(core);
            if (text.Contains(expected, StringComparison.Ordinal))
            {
                Check(true, $"Visible in native terminal: {expected}");
                return;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"Missing screen text: {expected}\nScreen: {await Screen(core)}");
    }

    private static async Task Capture(object core, string mode)
    {
        var screenshot = await ((IAsyncOperation<string>)Call(core, "CallDevToolsProtocolMethodAsync",
            "Page.captureScreenshot", "{\"format\":\"png\"}")!).AsTask();
        using var json = JsonDocument.Parse(screenshot);
        await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(Output)!, mode + ".png"),
            Convert.FromBase64String(json.RootElement.GetProperty("data").GetString()!));
    }

    private static Win32Peer Open(string environmentName)
    {
        var name = Environment.GetEnvironmentVariable(environmentName) ?? throw new InvalidOperationException(environmentName);
        var port = new Win32Peer(name, Baud);
        try { port.Open(); return port; }
        catch { port.Dispose(); throw; }
    }

    private static async Task<byte[]> ReadExactly(Win32Peer port, int count, CancellationToken token)
    {
        var result = new byte[count];
        var offset = 0;
        while (offset < count) offset += await port.ReadAsync(result.AsMemory(offset), token);
        return result;
    }

    private static async Task RunAsync(object window)
    {
        Com0ComTestLease? lease = null;
        object? model = null;
        Exception? failure = null;
        try
        {
            lease = await Com0ComTestLease.AcquireAsync(CancellationToken.None, Console.Error.WriteLine);
            model = Field(window, "_viewModel");
            Check(((string)Get(model, "CurrentProfilePath")).StartsWith(
                Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests"), StringComparison.OrdinalIgnoreCase),
                "Isolated profile");
            await InvokeAsync(model, "InitializeAsync");
            for (var i = 0; !(bool)Field(window, "_isXtermReady") || (bool)Get(model, "IsBusy"); i++)
            {
                if (i > 300) throw new TimeoutException("Terminal not ready");
                await Task.Delay(100);
            }
            Check(!(bool)Get(model, "IsConnected"), "Test process starts disconnected");
            Set(model, "FileLoggingEnabled", false);
            Set(model, "IsTerminalDirectInputEnabled", false);
            Set(model, "ShowRxTxDirectionPrefixInLogView", true);
            Call(Get(model, "Log"), "SetViewFilter", new object?[] { null });
            Set(Get(model, "Protocol"), "SelectedViewIndex", 0);
            Set(model, "SelectedPort", Environment.GetEnvironmentVariable("SERIAL_BRIDGE_TEST_DEVICE")!);
            Set(model, "SelectedBaudRate", Baud);
            SetEnum(model, "SelectedHandshake", "None");
            SetEnum(model, "SelectedParity", "None");
            SetEnum(model, "SelectedStopBits", "One");
            SetEnum(model, "SelectedRxEncoding", "Utf8");
            Set(model, "SelectedDataBits", 8);
            using var device = Open("SERIAL_BRIDGE_TEST_DEVICE_PEER");
            using var external = Open("SERIAL_BRIDGE_TEST_EXTERNAL");
            if (LatencySamples > 0)
            {
                await RunHexLatencyAsync(model, window, device, external, LatencySamples);
                return;
            }
            if (SoakMinutes > 0)
            {
                await RunHexSoakAsync(model, window, device, external, SoakMinutes);
                return;
            }
            await InvokeAsync(model, "ConnectAsync");
            Check((bool)Get(model, "IsConnected"), "Connected virtual device endpoint");
            Set(model, "SelectedBridgePort", Environment.GetEnvironmentVariable("SERIAL_BRIDGE_TEST_APP")!);
            var core = Get(Field(window, "XtermLogWebView"), "CoreWebView2");
            long expectedDeviceBytes = 0;
            long expectedExternalBytes = 0;

            foreach (var mode in new[] { "Terminal", "Hex" })
            {
                SetEnum(model, "SelectedRxDisplayMode", mode);
                await InvokeAsync(model, "ClearScreenAsync");
                await InvokeAsync(model, "StartBridgeAsync");
                Check((bool)Get(model, "IsBridgeActive"), $"{mode}: bridge active");
                Check((bool)Get(model, "IsRawBridgePriorityEnabled"), $"{mode}: device forwarding armed at startup");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var externalBytes = Encoding.UTF8.GetBytes("EXTERNAL_TO_DEVICE\r\n");
                await external.WriteAsync(externalBytes, deadline.Token);
                expectedDeviceBytes += externalBytes.Length;
                Check((await ReadExactly(device, externalBytes.Length, deadline.Token)).SequenceEqual(externalBytes), $"{mode}: external TX reaches device unchanged");
                await WaitForScreen(core, mode == "Terminal" ? "EXTERNAL_TO_DEVICE" : "45 58 54 45 52 4E 41 4C");
                var externalDisplay = mode == "Terminal" ? "EXTERNAL_TO_DEVICE" : "45 58 54 45 52 4E 41 4C";
                Check((await Screen(core)).Contains("EXT RX < " + externalDisplay), $"{mode}: external input is labelled EXT RX");
                Check((await Screen(core)).Split(externalDisplay).Length == 2, $"{mode}: external input appears once without device echo");

                var reply = Encoding.UTF8.GetBytes("DEVICE_REPLY\r\n");
                await device.WriteAsync(reply, deadline.Token);
                expectedExternalBytes += reply.Length;
                Check((await ReadExactly(external, reply.Length, deadline.Token)).SequenceEqual(reply), $"{mode}: device reply reaches external app unchanged");
                await WaitForScreen(core, mode == "Terminal" ? "DEVICE_REPLY" : "44 45 56 49 43 45 5F 52");
                // No UI wait between a command and its reply. A delayed
                // bridge formatter used to show the ACK before the QRY.
                var query = "QRY-42\r\n"u8.ToArray();
                var ack = "ACK-42\r\n"u8.ToArray();
                await external.WriteAsync(query, deadline.Token);
                Check((await ReadExactly(device, query.Length, deadline.Token)).SequenceEqual(query),
                    $"{mode}: exact decoder query");
                await device.WriteAsync(ack, deadline.Token);
                Check((await ReadExactly(external, ack.Length, deadline.Token)).SequenceEqual(ack),
                    $"{mode}: exact immediate response");
                expectedDeviceBytes += query.Length;
                expectedExternalBytes += ack.Length;
                var sent = mode == "Terminal" ? "QRY-42" : "51 52 59 2D 34 32";
                var received = mode == "Terminal" ? "ACK-42" : "41 43 4B 2D 34 32";
                await WaitForScreen(core, received);
                var text = await Screen(core);
                var requestAt = text.IndexOf("EXT RX < " + sent, StringComparison.Ordinal);
                Check(requestAt >= 0 && requestAt < text.IndexOf(received, StringComparison.Ordinal),
                    $"{mode}: request precedes reply");
                await Capture(core, mode + "-single");

                var noEnding = mode == "Terminal" ? Encoding.UTF8.GetBytes("NO_ENDING") : new byte[] { 0x00, 0x80, 0xFF };
                await external.WriteAsync(noEnding, deadline.Token);
                expectedDeviceBytes += noEnding.Length;
                Check((await ReadExactly(device, noEnding.Length, deadline.Token)).SequenceEqual(noEnding), $"{mode}: unterminated/binary TX preserved");
                await WaitForScreen(core, mode == "Terminal" ? "NO_ENDING" : "00 80 FF");
                if (mode == "Terminal")
                {
                    var korean = Encoding.UTF8.GetBytes("한글");
                    await external.WriteAsync(korean.AsMemory(0, 1), deadline.Token);
                    await Task.Delay(120, deadline.Token);
                    await external.WriteAsync(korean.AsMemory(1), deadline.Token);
                    expectedDeviceBytes += korean.Length;
                    Check((await ReadExactly(device, korean.Length, deadline.Token)).SequenceEqual(korean), "Split UTF-8 forwarded unchanged");
                    await WaitForScreen(core, "한글");
                }

                // Keep the virtual sender busy with small writes.
                // The native renderer must show incoming data before TX stops.
                var continuousBytes = Encoding.UTF8.GetBytes("STREAM");
                const int repetitions = 200;
                var read = ReadExactly(device, continuousBytes.Length * repetitions, deadline.Token);
                var send = Task.Run(async () =>
                {
                    for (var i = 0; i < repetitions; i++)
                    {
                        await external.WriteAsync(continuousBytes, deadline.Token);
                        await Task.Delay(5, deadline.Token);
                    }
                });
                try
                {
                    await WaitForScreen(core, mode == "Terminal" ? "STREAM" : "53 54 52 45 41 4D", attempts: 8);
                    Check(!send.IsCompleted, $"{mode}: continuous external traffic is visible while sender is still active");
                }
                finally
                {
                    await send;
                    Check(Enumerable.Repeat(continuousBytes, repetitions).SelectMany(b => b).SequenceEqual(await read),
                        $"{mode}: continuous external TX reaches device unchanged");
                    expectedDeviceBytes += continuousBytes.Length * repetitions;
                }
                await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(Output)!, mode + ".txt"), await Screen(core));
                await Capture(core, mode);
                await InvokeAsync(model, "StopBridgeAsync");
                Check(!(bool)Get(model, "IsBridgeActive"), $"{mode}: bridge stopped");
                Check(Convert.ToInt64(Get(model, "BridgeVirtualToDeviceByteCount")) == expectedDeviceBytes, $"{mode}: external-to-device counter matches exact bytes");
                Check(Convert.ToInt64(Get(model, "BridgeDeviceToVirtualByteCount")) == expectedExternalBytes, $"{mode}: device-to-external counter matches exact bytes");
                Check(Convert.ToInt64(Get(model, "BridgeDroppedByteCount")) == 0, $"{mode}: no transport drops");
                Check(Convert.ToInt64(Get(model, "BridgeErrorCount")) == 0, $"{mode}: no bridge errors");
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (model is not null)
            {
                try { await InvokeAsync(model, "DisconnectAsync"); }
                catch (Exception error) { failure ??= error; }
            }
            lease?.Dispose();
            Finish(failure);
        }
    }
}

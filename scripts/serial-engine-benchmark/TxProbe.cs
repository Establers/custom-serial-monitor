using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

// Separate from the RX benchmark. Check the meaning of send completion
// with CTS held low, plus the public service's per-call payload limit.
internal static class TxProbe
{
    internal static async Task RunAsync(CancellationToken token)
    {
        foreach (int holdMs in new[] { 200, 1500, 5500, 0 })
        {
            SourcePort.CheckPair();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var ct = deadline.Token;
            await using var peer = new SerialService();
            await using var sender = new SerialService();
            await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), ct);
            await sender.ConnectAsync(new()
            {
                PortName = "CNCA0",
                Handshake = holdMs > 0 ? SerialHandshakeMode.Rts : SerialHandshakeMode.None
            }, new(), ct);
            while (holdMs > 0 && sender.ControlLineStatus.Cts != false) await Task.Delay(10, ct);
            var frame = new byte[holdMs > 0 ? 64 : 256 * 1024];
            new Random(2048).NextBytes(frame);
            var start = Stopwatch.GetTimestamp();
            async Task<(double Ms, string? Error)> SendOnce()
            {
                try
                {
                    await sender.SendBytesAsync(frame, "", ct);
                    return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, null);
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
                {
                    return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, ex.Message);
                }
            }
            var send = SendOnce();
            if (holdMs > 0) await Task.Delay(holdMs, ct);
            var completedBeforeRelease = holdMs > 0 && send.IsCompleted;
            var receivedBeforeRelease = peer.ReceivedByteCount;
            if (holdMs > 0)
                await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, ct);
            var result = await send.WaitAsync(ct);
            if (result.Error is null)
                while (peer.ReceivedByteCount < frame.Length) await Task.Delay(2, ct);
            await Task.Delay(150, ct);
            int received = 0;
            while (peer.ReceivedBytes.TryRead(out var chunk))
            {
                using (chunk)
                {
                    if (chunk.Length > frame.Length - received ||
                        !chunk.Memory.Span.SequenceEqual(frame.AsSpan(received, chunk.Length)))
                        throw new InvalidDataException($"Unexpected TX data at offset {received}.");
                    received += chunk.Length;
                }
            }
            if (received != sender.WrittenByteCount || (result.Error is null && received != frame.Length))
                throw new InvalidDataException($"TX confirmed {sender.WrittenByteCount} bytes, peer received {received}.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Engine = "Win32", holdMs, requested = frame.Length, completedBeforeRelease,
                receivedBeforeRelease, result.Ms, result.Error, state = sender.ConnectionState.ToString(),
                reportedWritten = sender.WrittenByteCount, received
            }));
        }
    }
}

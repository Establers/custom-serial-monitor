using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

internal sealed class LabSession(SerialService service, FileStream raw, StreamWriter log, HexVerifier? hex, CancellationToken stop)
{
    private readonly ChannelReader<ReceivedByteChunk> _rx = service.ReceivedBytes;
    private readonly long _generation = service.ReceiveSessionGeneration;
    private readonly byte[] _buffer = new byte[LabProtocol.BatchSize * LabProtocol.FrameSize + 512];
    private long _sent, _chunks;
    private int _requests;
    internal long Frames { get; private set; }
    internal int Batches { get; private set; }
    internal int RateChecks { get; private set; }
    internal double MaxDeliveryGapMs { get; private set; }
    internal double MaxHexGapMs { get; private set; }
    internal HexTiming HexTiming { get; } = new();
    internal long EarlyIdleMarks { get; private set; }
    internal long IdleMarks { get; private set; }

    // A command is submitted once. Match its entire reply across arbitrary
    // native completions, including an ACK merged with the first frames.
    private async Task<int> ExchangeAsync(string label, byte[] tx, int? exactBytes = null, bool burst = false)
    {
        if (!service.IsConnected || service.ReceiveSessionGeneration != _generation || tx.Length != 0 && _rx.TryPeek(out _))
            throw new IOException("Session changed or unexpected RX before " + label);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(burst ? 30 : 4));
        var token = timeout.Token;
        var request = ++_requests;
        await log.WriteLineAsync(JsonSerializer.Serialize(new { request, label, at = DateTimeOffset.UtcNow, offset = raw.Position, tx = Convert.ToHexString(tx) }));
        int used = 0;
        long last = Stopwatch.GetTimestamp();
        try
        {
            if (tx.Length != 0)
            {
                await service.SendBytesAsync(tx, "", token);
                _sent += tx.Length;
            }
            while (true)
            {
                var chunk = await _rx.ReadAsync(token);
                long now = Stopwatch.GetTimestamp();
                var gap = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
                MaxDeliveryGapMs = Math.Max(MaxDeliveryGapMs, gap);
                bool transferred = false;
                try
                {
                    if (chunk.StreamOffset != raw.Position + used || chunk.Length == 0 || chunk.Length > _buffer.Length - used)
                        throw new InvalidDataException($"Invalid chunk at {raw.Position + used}, got {chunk.StreamOffset}, size {chunk.Length}.");
                    if (burst)
                    {
                        HexTiming.Observe(request, raw.Position + used, chunk.Length, last, chunk.ReceivedTimestamp, now);
                        MaxHexGapMs = Math.Max(MaxHexGapMs, gap);
                    }
                    last = now;
                    chunk.Memory.CopyTo(_buffer.AsMemory(used));
                    used += chunk.Length;
                    _chunks++;
                    if (chunk.EndsAtNativeIdleBoundary)
                    {
                        IdleMarks++;
                        if (burst && used < exactBytes) EarlyIdleMarks++;
                    }
                    if (hex != null)
                    {
                        hex.Transfer(chunk);
                        transferred = true;
                    }
                }
                finally { if (!transferred) chunk.Dispose(); }
                if (exactBytes is int size)
                {
                    if (used > size) throw new InvalidDataException($"Extra bytes in {label}: {used} > {size}.");
                    if (used == size) break;
                }
                else
                {
                    int lf = _buffer.AsSpan(0, used).IndexOf((byte)'\n');
                    if (used > 512 || lf >= 0 && (lf != used - 1 || lf < 1 || _buffer[lf - 1] != '\r'))
                        throw new InvalidDataException($"Invalid reply to {label}.");
                    if (lf >= 0) break;
                }
            }
            if (hex != null) await hex.VerifyAsync(_buffer.AsMemory(0, used), token);
            return used;
        }
        catch (OperationCanceledException ex) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException($"Request {request} ({label}) timed out after {used} RX bytes. TX will not be retried.", ex);
        }
        finally
        {
            await raw.WriteAsync(_buffer.AsMemory(0, used), CancellationToken.None);
        }
    }

    internal async Task<string> QueryAsync(string command, string? expected = null)
    {
        int n = await ExchangeAsync(command, Encoding.ASCII.GetBytes(command + "\r\n"));
        var reply = Encoding.ASCII.GetString(_buffer, 0, n - 2);
        await log.WriteLineAsync(JsonSerializer.Serialize(new { request = _requests, reply }));
        if (expected != null && reply != expected)
            throw new InvalidDataException($"Unexpected {command} response: {reply}.");
        return reply;
    }

    internal async Task<Dictionary<string, uint>> IdentifyAsync()
    {
        await QueryAsync("ID?", "ID NUCLEO-F103RB STM32F103RB SERIAL-LAB/1");
        string build = await QueryAsync("BUILD?");
        if (!System.Text.RegularExpressions.Regex.IsMatch(build, @"^BUILD version=1\.\d+\.\d+ protocol=1 id=[A-F0-9]{16}$"))
            throw new InvalidDataException("Unexpected firmware: " + build);
        await QueryAsync("SELFTEST", "SELFTEST PASS crc=PASS fixtures=PASS limits=PASS build=" + build[^16..]);
        if (!(await QueryAsync("MONITOR?")).StartsWith("MONITOR enabled=0 ", StringComparison.Ordinal))
            throw new InvalidDataException("A quiet LAB board is required.");
        return LabProtocol.CheckStatus(await QueryAsync("STATUS?"), null, 0);
    }

    // Explicit negative test only for a driver known to read back 00/00.
    // Neither a stale property nor disconnect/reopen counts as restoration.
    internal async Task CheckXonRollbackAsync()
    {
        var original = service.AppliedConfiguration ?? throw new IOException("No active configuration.");
        if (await service.ConfigureAsync(original, _generation, stop) != original)
            throw new IOException("Could not confirm original 8N1 configuration.");
        try
        {
            await service.ConfigureAsync(original with { Handshake = SerialHandshakeMode.XOn }, _generation, stop);
        }
        catch (IOException ex) when (ex.Message.Contains("XON/XOFF", StringComparison.Ordinal))
        {
            await log.WriteLineAsync(JsonSerializer.Serialize(new { rejected = ex.Message }));
            if (service.AppliedConfiguration != original || service.ReceiveSessionGeneration != _generation)
                throw new IOException("Configuration changed on rejection.", ex);
            // Do not reapply framing before the first HEX + binary ECHO.
            // All byte values, including 11/13, must still pass unmodified.
            await CheckQuietAsync();
            return;
        }
        await service.ConfigureAsync(original, _generation, stop);
        throw new InvalidOperationException("This port accepted XON/XOFF. Expected the rejecting ST-LINK driver.");
    }

    internal async Task<Dictionary<string, uint>> CheckRatesAsync(Dictionary<string, uint> before)
    {
        // Only the explicit rates test changes the board. Never resend a BAUD
        // command after a missing ACK, or send before READY at the new rate.
        int[] rates = [9600, 19200, 38400, 57600, 230400, 460800, 921600, 115200];
        foreach (int rate in rates)
        {
            await QueryAsync($"BAUD {rate}", $"OK BAUD {rate} SWITCH_IN_MS=500");
            if (await service.ChangeBaudRateAsync(rate, stop) != rate || service.AppliedBaudRate != rate ||
                service.AppliedConfiguration?.BaudRate != rate)
                throw new IOException($"Host did not confirm {rate} bps.");
            byte[] ready = Encoding.ASCII.GetBytes($"READY BAUD {rate}\r\n");
            await ExchangeAsync($"READY {rate}", [], ready.Length);
            if (!_buffer.AsSpan(0, ready.Length).SequenceEqual(ready))
                throw new InvalidDataException($"Missing READY at {rate} bps.");
            await QueryAsync($"PING baud-{rate}", $"PONG baud-{rate}");
            await ReadBurstAsync(20);
            await CheckQuietAsync();
            RateChecks++;
            Frames += 20;
        }
        return LabProtocol.CheckStatus(await QueryAsync("STATUS?"), before, RateChecks * 20, (uint)(RateChecks * 3 + 1));
    }

    private async Task ReadBurstAsync(int count)
    {
        string command = $"HEX {count}";
        byte[] ack = Encoding.ASCII.GetBytes($"OK HEX count={count}\r\n");
        await ExchangeAsync(command, Encoding.ASCII.GetBytes(command + "\r\n"), ack.Length + count * LabProtocol.FrameSize, burst: true);
        if (!_buffer.AsSpan().StartsWith(ack)) throw new InvalidDataException("Wrong HEX acknowledgement.");
        LabProtocol.CheckFrames(_buffer, ack.Length, count);
    }

    internal async Task<Dictionary<string, uint>> BatchAsync(int count, Dictionary<string, uint> before)
    {
        await ReadBurstAsync(count);
        uint sequence = (uint)(Batches + 1);
        byte[] payload = new byte[1024];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(sequence + i);
        var request = SerialLabWire.Encode(0x02, sequence, payload);
        var expected = SerialLabWire.Encode(0x82, sequence, payload);
        await ExchangeAsync($"ECHO {sequence}", request, expected.Length);
        if (!_buffer.AsSpan(0, expected.Length).SequenceEqual(expected))
            throw new InvalidDataException($"Unexpected binary echo {sequence}.");
        var after = LabProtocol.CheckStatus(await QueryAsync("STATUS?"), before, count);
        Batches++;
        Frames += count;
        return after;
    }

    internal async Task CheckQuietAsync()
    {
        await raw.FlushAsync(stop);
        // RX counters are incremented AFTER publication to the channel.
        await Task.Delay(100, stop);
        if (!service.IsConnected || service.ReceiveSessionGeneration != _generation ||
            service.LastError != null || service.ConnectionErrorCount != 0 ||
            HasLineErrors() || _rx.TryPeek(out _) ||
            raw.Position != service.ReceivedByteCount || _chunks != service.ReceivedChunkCount ||
            _sent != service.WrittenByteCount)
            throw new IOException($"Unexpected data, connection or driver error. RX {raw.Position}/{service.ReceivedByteCount}, chunks {_chunks}/{service.ReceivedChunkCount}, TX {_sent}/{service.WrittenByteCount}. {service.LastError} {service.LastSerialErrorSummary}");
    }

    internal void CheckClosed()
    {
        if (service.ConnectionState != SerialConnectionState.Disconnected || !_rx.Completion.IsCompletedSuccessfully ||
            service.ReceivedByteCount != raw.Position || service.ConnectionErrorCount != 0 ||
            HasLineErrors())
            throw new IOException($"Unclean close: {service.ConnectionState}, RX {service.ReceivedByteCount}/{raw.Position}, {service.LastError}.");
    }

    // The transport counts CE_RXOVER / CE_OVERRUN as overrun. RX80FULL
    // alone is a pressure warning, recorded separately in progress.jsonl.
    private bool HasLineErrors() => service.SerialOverrunErrorCount != 0 ||
        service.SerialFrameErrorCount != 0 || service.SerialParityErrorCount != 0 ||
        service.SerialLineErrorBoundarySuppressionCount != 0;
}

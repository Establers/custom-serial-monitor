using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

internal sealed record Measurement(long[] Native, long[] Delivered, int Bytes, int MismatchedFrames,
    long ServiceBytes, long Chunks, long Overruns, long Warnings, long Framing, long Parity,
    double Seconds, double CpuMs, ulong Cycles, long PrivateStart, long PrivateEnd, long WorkingSet,
    long PeakWorkingSet, long Allocated, int Collections, long HeapStart, long HeapEnd, double OpenMs);

internal sealed class Receiver(Workload test)
{
    private readonly byte[] _frame = test.Frame();
    private readonly long[] _native = new long[test.Count];
    private readonly long[] _delivered = new long[test.Count];
    private int _received, _badFrames;
    private bool _damaged, _end;

    // COM reads can split a single write or merge many writes. Count at the
    // last byte of each frame, and validate the entire stream, including IDs.
    private void Accept(ReceivedByteChunk chunk, long now)
    {
        var span = chunk.Bytes.AsSpan();
        while (!span.IsEmpty)
        {
            int index = _received / test.Size, offset = _received % test.Size;
            int take = Math.Min(test.Size - offset, span.Length);
            if (offset == 0) BinaryPrimitives.WriteInt32LittleEndian(_frame, index);
            if (test.Rate == 0 && offset + take == test.Size)
            {
                // In saturation tests the source marks the final byte of
                // the last frame. A marker followed by more data is invalid.
                if (_end) _damaged = true;
                _end = span[take - 1] == 1;
                _frame[^1] = _end ? (byte)1 : (byte)0;
            }
            if (!span[..take].SequenceEqual(_frame.AsSpan(offset, take))) _damaged = true;
            span = span[take..];
            _received += take;
            if (offset + take != test.Size) continue;
            if (_damaged) _badFrames++;
            _damaged = false;
            if (index >= test.Count) continue;
            _native[index] = chunk.ReceivedTimestamp;
            _delivered[index] = now;
        }
    }

    private async Task ReadAsync(SerialService service, int count, int pauseMs, CancellationToken token)
    {
        var reader = service.ReceivedBytes;
        while (!_end && _received < count * test.Size)
        {
            var chunk = await reader.ReadAsync(token).ConfigureAwait(false);
            Accept(chunk, Stopwatch.GetTimestamp());
            if (pauseMs > 0)
            {
                await Task.Delay(pauseMs, token).ConfigureAwait(false);
                pauseMs = 0;
            }
        }
    }

    internal async Task RunAsync(SerialEngine engine, CancellationToken token)
    {
        AppContext.SetSwitch("SerialMonitor.UseTemporaryRuntimeStorage", true);
        using var process = Process.GetCurrentProcess();
        await using var service = new SerialService();
        var settings = new SerialSettings { PortName = "CNCA0", BaudRate = test.Baud, Engine = engine };
        var startOpen = Stopwatch.GetTimestamp();
        await service.ConnectAsync(settings, new() { UseNativeIdleTimeout = false }, token);
        double openMs = Stopwatch.GetElapsedTime(startOpen).TotalMilliseconds;
        // A failed prior trial can leave bytes in the virtual UART FIFO.
        // The source is still waiting for our handshake here.
        await Task.Delay(150, token);
        long preexisting = 0;
        while (service.ReceivedBytes.TryRead(out var previous)) preexisting += previous.Bytes.Length;
        if (preexisting > 0) Console.Error.WriteLine($"Before warmup: {preexisting} stale bytes.");
        var warm = new Receiver(test.Warmup);
        Console.WriteLine("warm");
        await warm.ReadAsync(service, Workload.WarmCount, 0, token);
        await Task.Delay(120, token);
        if (warm._badFrames != 0 || warm._received != Workload.WarmCount * test.Warmup.Size ||
            service.ReceivedByteCount != preexisting + warm._received || service.ReceivedBytes.TryPeek(out _))
            throw new IOException($"Warmup failed: consumed {warm._received}, service {service.ReceivedByteCount}, corrupt frames {warm._badFrames}.");

        long initialBytes = service.ReceivedByteCount, initialChunks = service.ReceivedChunkCount;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(test.Seconds + 22));
        _ = Cycles(process);
        long heapStart = GC.GetTotalMemory(true);
        process.Refresh();
        long privateStart = process.PrivateMemorySize64;
        long allocated = GC.GetTotalAllocatedBytes(true);
        int collections = GC.CollectionCount(0);
        ulong cycles = Cycles(process);
        var cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        Console.WriteLine("ready");
        try
        {
            await ReadAsync(service, test.Count, test.PauseMs, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { }
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var elapsedCpu = process.TotalProcessorTime - cpu;
        ulong elapsedCycles = Cycles(process) - cycles;
        long allocatedDelta = GC.GetTotalAllocatedBytes(true) - allocated;
        int gcCount = GC.CollectionCount(0) - collections;
        process.Refresh();
        long privateEnd = process.PrivateMemorySize64, working = process.WorkingSet64, peak = process.PeakWorkingSet64;
        await Task.Delay(150, token);
        while (service.ReceivedBytes.TryRead(out var tail)) Accept(tail, Stopwatch.GetTimestamp());
        if (!service.IsConnected || service.ConnectionErrorCount != 0)
            throw new IOException(service.LastError ?? "Receiver disconnected");
        if (test.Rate == 0 && !_end) _badFrames++;
        int frames = Math.Min(_received / test.Size, test.Count);
        var heapEnd = GC.GetTotalMemory(true);
        var result = new Measurement(_native[..frames], _delivered[..frames], _received, _badFrames,
            service.ReceivedByteCount - initialBytes, service.ReceivedChunkCount - initialChunks,
            service.SerialOverrunErrorCount, service.SerialRxOverErrorCount,
            service.SerialFrameErrorCount, service.SerialParityErrorCount,
            seconds, elapsedCpu.TotalMilliseconds, elapsedCycles, privateStart, privateEnd, working,
            peak, allocatedDelta, gcCount, heapStart, heapEnd, openMs);
        await service.DisconnectAsync(token);
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private static ulong Cycles(Process process) =>
        QueryProcessCycleTime(process.SafeHandle, out var value) ? value : throw new Win32Exception();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryProcessCycleTime(SafeProcessHandle process, out ulong cycles);
}

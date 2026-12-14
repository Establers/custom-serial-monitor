using System.Diagnostics;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

internal readonly record struct BridgeTotals(long Bytes, long Chunks, long LostBytes, long LostChunks);

public sealed record BridgeDirectionStatistics(
    string Rate, string Total, string Pending, string Lost, string WaitTime, string Peak, string Chunks)
{
    internal static BridgeDirectionStatistics Create(BridgeTotals current, BridgeTotals baseline,
        long previousBytes, double seconds, BridgeQueueSnapshot queue)
    {
        var rate = seconds > 0 ? Math.Max(0, current.Bytes - previousBytes) / seconds : 0;
        return new($"{Size(rate)}/s", Size(current.Bytes - baseline.Bytes), Size(queue.Bytes),
            Size(current.LostBytes - baseline.LostBytes), $"{queue.OldestMs:N1} ms",
            $"{Size(queue.PeakBytes)} / {Size(queue.Capacity)}",
            $"{current.Chunks - baseline.Chunks:N0} / {queue.Chunks:N0} / {current.LostChunks - baseline.LostChunks:N0}");
    }

    private static string Size(double bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < 1024 * 1024 => $"{bytes / 1024:N1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024 * 1024):N1} MB",
        _ => $"{bytes / (1024 * 1024 * 1024):N1} GB"
    };
}

public sealed record BridgeStatistics(BridgeDirectionStatistics ToVirtual, BridgeDirectionStatistics ToDevice,
    string Duration, string Errors, string RecentErrors, string Overflows);

// Sample on the UI status timer. Never clear transport or health counters.
internal sealed class BridgeStatisticsMeter
{
    private readonly Queue<string> _errors = new();
    private BridgeTotals _virtualBase, _deviceBase;
    private long _errorBase, _overflowBase, _previousVirtual, _previousDevice;
    private long _lastTick = Stopwatch.GetTimestamp();

    public void RecordError(string message)
    {
        lock (_errors)
        {
            if (_errors.Count == 5) _errors.Dequeue();
            _errors.Enqueue($"{DateTime.Now:HH:mm:ss}  {message[..Math.Min(240, message.Length)]}");
        }
    }

    public BridgeStatistics Sample(ISerialBridgeService service, long logErrors, bool reset = false)
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = !reset && service.IsRunning ? Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds : 0;
        var toVirtual = new BridgeTotals(service.DeviceToVirtualByteCount, service.DeviceToVirtualChunkCount,
            service.DroppedDeviceToVirtualByteCount, service.DroppedDeviceToVirtualChunkCount);
        var toDevice = new BridgeTotals(service.VirtualToDeviceByteCount, service.VirtualToDeviceChunkCount,
            service.DroppedVirtualToDeviceByteCount, service.DroppedVirtualToDeviceChunkCount);
        var queues = service.ReadQueues(reset);
        var duration = service.ConnectionDuration;
        var overflows = service.QueueOverflowCount;
        string history;
        long errors;
        lock (_errors)
        {
            errors = service.ErrorCount + logErrors;
            if (reset)
            {
                _virtualBase = toVirtual;
                _deviceBase = toDevice;
                _overflowBase = overflows;
                _errorBase = errors;
                _errors.Clear();
            }
            history = string.Join(Environment.NewLine, _errors.Reverse());
        }
        var sample = new BridgeStatistics(
            BridgeDirectionStatistics.Create(toVirtual, _virtualBase, _previousVirtual, seconds, queues.ToVirtual),
            BridgeDirectionStatistics.Create(toDevice, _deviceBase, _previousDevice, seconds, queues.ToDevice),
            $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}",
            $"{errors - _errorBase:N0}", history, $"{overflows - _overflowBase:N0}");
        _lastTick = now;
        _previousVirtual = toVirtual.Bytes;
        _previousDevice = toDevice.Bytes;
        return sample;
    }
}

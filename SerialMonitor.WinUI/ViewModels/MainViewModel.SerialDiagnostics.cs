using System.Diagnostics;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private bool _lastTxHeld;
    private bool IsTxHeld => _serialService is SerialService { IsTxHeld: true };
    private static string TxHoldText => UiText.Get("SerialTxHold", "TX paused · Check the device and reconnect");

    private long _rateGeneration, _sampleTime, _sampleRx, _sampleTx;
    private double _rxRate, _txRate;

    private void SampleSerialRates()
    {
        if (_serialService is not SerialService serial) return;
        long now = Stopwatch.GetTimestamp();
        long generation = serial.ReceiveSessionGeneration;
        long rx = serial.ReceivedByteCount, tx = serial.WrittenByteCount;
        if (serial.IsConnected && _rateGeneration == generation && _sampleTime != 0 && now > _sampleTime)
        {
            var seconds = Stopwatch.GetElapsedTime(_sampleTime, now).TotalSeconds;
            _rxRate = Math.Max(0, rx - _sampleRx) / seconds;
            _txRate = Math.Max(0, tx - _sampleTx) / seconds;
        }
        else _rxRate = _txRate = 0;
        _sampleTime = now;
        _rateGeneration = generation;
        _sampleRx = rx;
        _sampleTx = tx;
    }

    private string CreateTxStatus()
    {
        if (IsTxHeld) return TxHoldText;
        if (_serialService is not SerialService serial) return "TX";
        var queue = serial.TxQueue;
        var text = $"TX {serial.WrittenByteCount:N0} B";
        if (queue.Count == 0) return text;
        return text + " · " + UiText.Format("SerialTxPending", "{0:N0} pending / {1:N0} B", queue.Count, queue.Bytes);
    }

    private string CreateSerialDiagnostics()
    {
        if (_serialService is not SerialService serial) return "";
        var queue = serial.TxQueue;
        var newline = Environment.NewLine;
        var tx = $"TX pending {queue.Count} / {queue.Bytes:N0} B, peak {queue.PeakBytes:N0} B, " +
            $"oldest {queue.Oldest.TotalMilliseconds:N0} ms, held {serial.IsTxHeld}.{newline}";
        if (serial.IsTxHeld) tx += (queue.Hold ?? serial.LastError ?? TxHoldText) + newline;
        if (serial.RxTiming is not { } timing) return tx;
        if (serial.IsConnected && _rateGeneration == serial.ReceiveSessionGeneration && _sampleTime > 0)
            tx += $"RX {_rxRate:N0} B/s, TX {_txRate:N0} B/s.{newline}";
        var (peak, capacity) = timing.DriverQueue;
        tx += $"Driver RX queue sampled peak {peak:N0} B / " +
            (capacity == 0 ? "n/a" : $"{capacity:N0} B") + newline;
        tx += timing.HexBoundarySummary();

        static string Ms(long ticks) => ticks < 0 ? "n/a" : $"{ticks * 1000d / Stopwatch.Frequency:F3} ms";
        var (firstRead, delays, max) = timing.Snapshot();
        if (delays.Length == 0) return tx;
        long Percentile(int p) => delays[(delays.Length * p + 99) / 100 - 1];
        return tx + $"Last TX start to next RX read {Ms(firstRead)}.{newline}" +
            $"RX read to consumer, last {delays.Length} chunks: P50 {Ms(Percentile(50))}, " +
            $"P95 {Ms(Percentile(95))}, P99 {Ms(Percentile(99))}.{newline}" +
            (max.Ticks == 0 ? "" : $"Max RX delivery gap {Ms(max.Ticks)} at offset {max.Offset:N0}, {max.Length:N0} B. " +
            $"Read gap {Ms(max.ReadGap)}, previous/current consumer delay {Ms(max.PreviousDelay)} / {Ms(max.Delay)}.{newline}");
    }
}

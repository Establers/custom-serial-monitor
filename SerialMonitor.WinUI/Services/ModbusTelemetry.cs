using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal interface IModbusTelemetrySource
{
    ModbusTelemetry Telemetry { get; }
}

internal sealed record DeviceReport(int Unit, long Success, long Failures, long Consecutive,
    DateTimeOffset? LastSuccess, ResponseTimes Times);

internal readonly record struct RegisterSample(DateTimeOffset Time, double Value);
internal readonly record struct RegisterRange(double? Minimum, double? Maximum)
{
    public bool Contains(double value) => double.IsFinite(value) && !(value < Minimum || value > Maximum);
}

internal sealed record RegisterChannel(ModbusReadRequest Request, int Address, ModbusValueType Type,
    double Scale, bool SwapBytes, bool SwapWords, string Unit)
{
    public static RegisterChannel? Create(ModbusMonitorSettings settings, int address)
    {
        var start = settings.Address;
        var end = start + settings.Quantity;
        if (address < start || address >= end) return null;

        // Mirror the register table. Each gap between named items starts its own
        // sequence of unnamed rows. A saved limit must still point at a row start.
        foreach (var item in settings.Items)
        {
            if (item.Address == address)
                return new(settings.Request, address, item.ValueType, item.Scale, item.SwapBytes, item.SwapWords, item.Unit);
            if (item.Address < address) start = Math.Max(start, item.Address + item.RegisterCount);
            else end = Math.Min(end, item.Address);
        }
        var bit = settings.Function <= 2;
        var type = bit ? ModbusValueType.UInt16 : settings.ValueType;
        var width = type is ModbusValueType.UInt16 or ModbusValueType.Int16 ? 1 : 2;
        if (address < start || address + width > end || (address - start) % width != 0) return null;
        return new(settings.Request, address, type, bit ? 1 : settings.Scale,
            !bit && settings.SwapBytes, !bit && settings.SwapWords, "");
    }

    public ModbusItemDefinition Definition => new()
    {
        Address = Address, ValueType = Type, Scale = Scale, SwapBytes = SwapBytes, SwapWords = SwapWords
    };
}

internal sealed record RegisterAlert(RegisterChannel Channel, RegisterSample Sample, RegisterRange Range);

// Single background exchange producer. No UI subscription or timer is needed to retain samples.
internal sealed class ModbusTelemetry(Func<long>? receiveGeneration = null)
{
    private sealed class Device
    {
        public long Success, Failures, Consecutive;
        public DateTimeOffset? LastSuccess;
        public readonly Queue<double> Times = new();
    }

    private sealed class Series
    {
        public readonly Queue<(DateTimeOffset Time, ushort[] Values)> Reads = new();
        public long Sequence;
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Device> _devices = new();
    private readonly Dictionary<ModbusReadRequest, Series> _history = new();
    private readonly Dictionary<RegisterChannel, RegisterRange> _ranges = new();
    private readonly Dictionary<RegisterChannel, RegisterAlert> _alerts = new();
    private long _generation;
    private long _sequence;

    public long ConnectionGeneration
    {
        get { lock (_gate) return SynchronizeConnection(); }
    }

    public void BindConnection(long generation)
    {
        lock (_gate) SynchronizeConnection(generation);
    }

    // Called under _gate. The serial session counter increases on each open.
    // Check it even before the first new read or UI refresh, and never let
    // a late exchange from an older session switch telemetry back.
    private long SynchronizeConnection(long generation = 0)
    {
        generation = Math.Max(generation, receiveGeneration?.Invoke() ?? 0);
        if (generation <= _generation) return _generation;
        _generation = generation;
        _ranges.Clear();
        _devices.Clear();
        _history.Clear();
        _alerts.Clear();
        return _generation;
    }

    public void Record(long generation, int unit, double? elapsed, ModbusMonitorSettings? settings, ushort[]? values)
    {
        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            if (generation != SynchronizeConnection(generation)) return;
            if (!_devices.TryGetValue(unit, out var device)) _devices[unit] = device = new();
            if (elapsed is null)
            {
                device.Failures++;
                device.Consecutive++;
                return;
            }
            device.Success++;
            device.Consecutive = 0;
            device.LastSuccess = now;
            if (double.IsFinite(elapsed.Value) && elapsed > 0)
            {
                if (device.Times.Count == 256) device.Times.Dequeue();
                device.Times.Enqueue(elapsed.Value);
            }
            if (settings is null || values is null || values.Length != settings.Quantity) return;
            var request = settings.Request;
            if (!_history.TryGetValue(request, out var series))
            {
                if (_history.Count == 64) _history.Remove(_history.MinBy(pair => pair.Value.Sequence).Key);
                _history[request] = series = new();
            }
            series.Sequence = ++_sequence;
            // At most 16,000 raw cells per request, including large coil reads.
            if (series.Reads.Count == Math.Min(120, 16000 / values.Length)) series.Reads.Dequeue();
            series.Reads.Enqueue((now, values));
            foreach (var (channel, range) in _ranges)
            {
                if (channel.Request != request || RegisterChannel.Create(settings, channel.Address) != channel) continue;
                var sample = Decode(channel, channel.Definition, now, values);
                if (!range.Contains(sample.Value)) _alerts[channel] = new(channel, sample, range);
            }
        }
    }

    private static RegisterSample Decode(RegisterChannel channel, ModbusItemDefinition definition,
        DateTimeOffset time, ushort[] values)
    {
        var words = values.AsSpan(channel.Address - channel.Request.Address);
        // The item editor and register table use exact decimal scaling for integers.
        // Round only once to the same double as a typed limit (e.g. 3 × 0.1 = 0.3).
        if (channel.Type != ModbusValueType.Float32 && !double.IsInteger(channel.Scale) &&
            double.TryParse(ModbusItemCodec.FormatEngineeringValue(words, definition), out var scaled))
            return new(time, scaled);
        return new(time, ModbusItemCodec.Decode(words, definition).Value);
    }

    public RegisterSample[] History(RegisterChannel channel)
    {
        (DateTimeOffset Time, ushort[] Values)[] reads;
        lock (_gate)
        {
            SynchronizeConnection();
            reads = _history.TryGetValue(channel.Request, out var series) ? series.Reads.ToArray() : [];
        }
        var definition = channel.Definition;
        return reads.Select(r => Decode(channel, definition, r.Time, r.Values)).ToArray();
    }

    public RegisterRange Range(RegisterChannel channel)
    {
        lock (_gate)
        {
            SynchronizeConnection();
            return _ranges.GetValueOrDefault(channel);
        }
    }

    public bool SetRange(long generation, RegisterChannel channel, RegisterRange range)
    {
        lock (_gate)
        {
            if (generation != SynchronizeConnection()) return false;
            if (range == default) _ranges.Remove(channel);
            else
            {
                if (range.Minimum > range.Maximum || range.Minimum is double min && !double.IsFinite(min) ||
                    range.Maximum is double max && !double.IsFinite(max) ||
                    (!_ranges.ContainsKey(channel) && _ranges.Count >= 128)) return false;
                _ranges[channel] = range;
            }
            _alerts.Remove(channel);
            return true;
        }
    }

    public RegisterAlert[] Alerts()
    {
        lock (_gate)
        {
            SynchronizeConnection();
            return _alerts.Values.ToArray();
        }
    }

    public void Acknowledge(long generation, RegisterAlert alert)
    {
        lock (_gate)
            if (generation == SynchronizeConnection() && ReferenceEquals(_alerts.GetValueOrDefault(alert.Channel), alert))
                _alerts.Remove(alert.Channel);
    }

    public DeviceReport[] Reports()
    {
        (int Unit, long Success, long Failures, long Consecutive, DateTimeOffset? Last, double[] Times)[] data;
        lock (_gate)
        {
            SynchronizeConnection();
            data = _devices.Select(p => (p.Key, p.Value.Success, p.Value.Failures,
                p.Value.Consecutive, p.Value.LastSuccess, p.Value.Times.ToArray())).ToArray();
        }
        return data.OrderBy(d => d.Unit).Select(d => new DeviceReport(d.Unit, d.Success, d.Failures,
            d.Consecutive, d.Last, ResponseTimes.Summarize(d.Times))).ToArray();
    }
}

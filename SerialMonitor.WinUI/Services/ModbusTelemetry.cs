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
        var item = settings.Items.FirstOrDefault(i => i.Address == address);
        var bit = settings.Function <= 2;
        var type = item?.ValueType ?? (bit ? ModbusValueType.UInt16 : settings.ValueType);
        var width = type is ModbusValueType.UInt16 or ModbusValueType.Int16 ? 1 : 2;
        if (address < settings.Address || address + width > settings.Address + settings.Quantity ||
            (width == 2 && item is null && settings.Items.Any(i => i.Address == address + 1))) return null;
        return new(settings.Request, address, type, item?.Scale ?? (bit ? 1 : settings.Scale),
            item?.SwapBytes ?? (!bit && settings.SwapBytes), item?.SwapWords ?? (!bit && settings.SwapWords), item?.Unit ?? "");
    }

    public ModbusItemDefinition Definition => new()
    {
        Address = Address, ValueType = Type, Scale = Scale, SwapBytes = SwapBytes, SwapWords = SwapWords
    };
}

internal sealed record RegisterAlert(RegisterChannel Channel, RegisterSample Sample, RegisterRange Range);

// Single background exchange producer. No UI subscription or timer is needed to retain samples.
internal sealed class ModbusTelemetry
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
    private long? _generation;
    private long _sequence;

    public void BindConnection(long generation)
    {
        lock (_gate)
        {
            if (_generation == generation) return;
            if (_generation.HasValue) _ranges.Clear();
            _generation = generation;
            _devices.Clear();
            _history.Clear();
            _alerts.Clear();
        }
    }

    public void Record(long generation, int unit, double? elapsed, ModbusMonitorSettings? settings, ushort[]? values)
    {
        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            BindConnection(generation);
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
        DateTimeOffset time, ushort[] values) =>
        new(time, ModbusItemCodec.Decode(values.AsSpan(channel.Address - channel.Request.Address), definition).Value);

    public RegisterSample[] History(RegisterChannel channel)
    {
        (DateTimeOffset Time, ushort[] Values)[] reads;
        lock (_gate) reads = _history.TryGetValue(channel.Request, out var series) ? series.Reads.ToArray() : [];
        var definition = channel.Definition;
        return reads.Select(r => Decode(channel, definition, r.Time, r.Values)).ToArray();
    }

    public RegisterRange Range(RegisterChannel channel)
    {
        lock (_gate) return _ranges.GetValueOrDefault(channel);
    }

    public bool SetRange(RegisterChannel channel, RegisterRange range)
    {
        lock (_gate)
        {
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
        lock (_gate) return _alerts.Values.ToArray();
    }

    public void Acknowledge(RegisterAlert alert)
    {
        lock (_gate)
            if (_alerts.GetValueOrDefault(alert.Channel) == alert) _alerts.Remove(alert.Channel);
    }

    public DeviceReport[] Reports()
    {
        (int Unit, long Success, long Failures, long Consecutive, DateTimeOffset? Last, double[] Times)[] data;
        lock (_gate) data = _devices.Select(p => (p.Key, p.Value.Success, p.Value.Failures,
            p.Value.Consecutive, p.Value.LastSuccess, p.Value.Times.ToArray())).ToArray();
        return data.OrderBy(d => d.Unit).Select(d => new DeviceReport(d.Unit, d.Success, d.Failures,
            d.Consecutive, d.Last, ResponseTimes.Summarize(d.Times))).ToArray();
    }
}

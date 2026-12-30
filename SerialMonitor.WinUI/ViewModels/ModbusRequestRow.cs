using Microsoft.UI.Xaml;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class ModbusRequestRow : ViewModelBase
{
    private readonly ModbusSensorDefinition? _product;
    private string? _description;
    private DateTimeOffset _asOf;

    internal ModbusRequestRow(ModbusRequestActivity activity, DateTimeOffset asOf, ModbusSensorDefinition? product)
    {
        Activity = activity;
        _asOf = asOf;
        _product = product;
    }

    public ModbusRequestActivity Activity { get; private set; }
    public ModbusRequestKey Key => Activity.Key;
    public string Unit => Key.Unit.ToString();
    public string Function => Key.Function.ToString("X2");
    public string Address => FormatAddress(Key);
    public string Identifier => Identify(Key);
    public string Description => _description ??= Describe();
    public string Count => Activity.Count.ToString("N0");
    public string Exceptions => Activity.Exceptions.ToString("N0");
    public Visibility ErrorVisibility => Activity.Exceptions == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility NoErrorVisibility => Activity.Exceptions == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Average => Activity.AverageMs is double ms ? Milliseconds(ms) : "—";
    public string Period => Activity.PeriodMs is double ms
        ? ms >= 1000 ? UiText.Format("RequestSeconds", "{0:0.##} s", ms / 1000) : Milliseconds(ms)
        : Activity.HasInterval ? UiText.Get("RequestIrregular", "Irregular") : "—";
    public string RecentRequest => Age(Activity.LastRequest);
    public string RecentReply => !Key.HasDistinctReply ? "—" : Activity.LastReply is { } last ? Age(last)
        : UiText.Get("RequestUnconfirmed", "Unconfirmed");
    public bool ReplyBehind => Activity.PeriodMs is { } period && Key.HasDistinctReply &&
        Activity.LastReply is { } last && (Activity.LastRequest - last).TotalMilliseconds >= 3 * period;
    public Visibility WarningVisibility => ReplyBehind ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalVisibility => ReplyBehind ? Visibility.Collapsed : Visibility.Visible;
    public string Summary => $"{Identifier} · {Description}\n" +
        UiText.Format("RequestRowSummary", "Requests {0} · exceptions {1} · mean {2} ({3} samples)\nLast request {4} · last reply {5}",
            Count, Exceptions, Average, Activity.TimedReplies, LocalTime(Activity.LastRequest),
            Activity.LastReply is { } reply ? LocalTime(reply) : RecentReply);

    private static string LocalTime(DateTimeOffset timestamp) => timestamp.ToLocalTime().ToString("HH:mm:ss.fff");
    private static string Milliseconds(double ms) => ms < .1 ? "<0.1 ms" : $"{ms:0.#} ms";
    private string Age(DateTimeOffset time) => UiText.Format("RequestSecondsAgo", "{0:0.#} s ago", (_asOf - time).TotalSeconds);
    internal static string Identify(ModbusRequestKey key) => $"ID {key.Unit} · FC{key.Function:X2} · {FormatAddress(key)}";

    private static string FormatAddress(ModbusRequestKey key)
    {
        var range = ModbusObservedValues.RangeText(key.Address, key.Quantity);
        return key.WriteQuantity == 0 ? range : $"R {range} / W {ModbusObservedValues.RangeText(key.WriteAddress, key.WriteQuantity)}";
    }

    private string Describe()
    {
        var key = Key;
        var area = key.Function switch { 5 or 15 => 1, 6 or 16 or 22 or 23 => 3, _ => key.Function };
        var names = PointNames(area, key.Address, key.Quantity);
        if (key.WriteQuantity > 0)
        {
            var write = PointNames(3, key.WriteAddress, key.WriteQuantity);
            if (names is not null || write is not null)
                return $"R {names ?? ModbusObservedValues.RangeText(key.Address, key.Quantity)} / W {write ?? ModbusObservedValues.RangeText(key.WriteAddress, key.WriteQuantity)}";
        }
        else if (names is not null)
            return key.Function <= 4 ? UiText.Format("RequestReadPoint", "Read {0}", names)
                : UiText.Format("RequestWritePoint", "Write {0}", names);
        return UiText.Get($"RequestFunction{Function}", ModbusRtuFrame.FunctionName(key.Function));
    }

    private string? PointNames(int area, int address, int quantity)
    {
        if (_product is null) return null;
        ModbusSensorPoint? first = null;
        int count = 0, end = address + quantity;
        foreach (var point in _product.Points)
        {
            if (point.Area != area || point.Address < address || point.Address >= end ||
                point.Address + point.Item().RegisterCount > end) continue;
            if (first is null || point.Address < first.Address) first = point;
            count++;
        }
        if (first is null) return null;
        return count == 1 ? first.Name : UiText.Format("RequestPointCount", "{0} + {1} more", first.Name, count - 1);
    }

    // Keep the same item while its metrics change so keyboard focus and scroll position survive.
    internal void Update(ModbusRequestActivity activity, DateTimeOffset asOf)
    {
        if (ReferenceEquals(Activity, activity))
        {
            if (_asOf == asOf) return;
            _asOf = asOf;
            OnPropertyChanged(nameof(RecentRequest));
            if (activity.LastReply.HasValue) OnPropertyChanged(nameof(RecentReply));
            return;
        }
        var previous = Activity;
        var behind = ReplyBehind;
        Activity = activity;
        _asOf = asOf;
        if (previous.Count != activity.Count) OnPropertyChanged(nameof(Count));
        if (previous.AverageMs != activity.AverageMs) OnPropertyChanged(nameof(Average));
        if (previous.PeriodMs != activity.PeriodMs || previous.HasInterval != activity.HasInterval) OnPropertyChanged(nameof(Period));
        if (previous.Exceptions != activity.Exceptions)
        {
            OnPropertyChanged(nameof(Exceptions));
            OnPropertyChanged(nameof(ErrorVisibility));
            OnPropertyChanged(nameof(NoErrorVisibility));
        }
        OnPropertyChanged(nameof(RecentRequest));
        if (activity.LastReply.HasValue || previous.LastReply.HasValue) OnPropertyChanged(nameof(RecentReply));
        if (behind != ReplyBehind)
        {
            OnPropertyChanged(nameof(WarningVisibility));
            OnPropertyChanged(nameof(NormalVisibility));
        }
        if (previous.LastRequest != activity.LastRequest || previous.LastReply != activity.LastReply ||
            previous.Count != activity.Count || previous.Exceptions != activity.Exceptions ||
            previous.TimedReplies != activity.TimedReplies || previous.AverageMs != activity.AverageMs)
            OnPropertyChanged(nameof(Summary));
    }
}

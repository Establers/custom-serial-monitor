using System.Globalization;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

internal enum EventCollectionState { Disconnected, Reconnecting, DetectorStopped, NoRules, Collecting, ViewPaused }

public sealed class EventStatisticsViewModel : ViewModelBase
{
    private readonly EventStatistics _statistics;
    private long _revision = -1;
    private int _sortIndex;
    private long _total;
    private long _ungrouped;
    private EventCollectionState _state;
    private string _port = string.Empty;
    private DateTimeOffset? _startedAt;
    private long _autoReconnects;

    public EventStatisticsViewModel(EventStatistics statistics)
    {
        _statistics = statistics;
        ResetCommand = new AsyncRelayCommand(() =>
        {
            _statistics.Reset();
            Refresh();
            return Task.CompletedTask;
        }, () => _total > 0 || _autoReconnects > 0);
    }

    internal bool IsVisible { get; set; }

    public AsyncRelayCommand ResetCommand { get; }
    public BulkObservableCollection<EventStatisticsRow> Rows { get; } = new();
    public bool IsEmpty => _total == 0;
    public string Status
    {
        get
        {
            var state = _state switch
            {
                EventCollectionState.Reconnecting => UiText.Get("EventStatsReconnecting", "Waiting to reconnect"),
                EventCollectionState.DetectorStopped => UiText.Get("EventStatsStopped", "Event detector stopped"),
                EventCollectionState.NoRules => UiText.Get("EventStatsNoRules", "No event rules enabled for this mode"),
                EventCollectionState.Collecting => UiText.Get("EventStatsCollecting", "Collecting"),
                EventCollectionState.ViewPaused => UiText.Get("EventStatsPaused", "Collecting · View paused"),
                _ => UiText.Get("EventStatsDisconnected", "Disconnected")
            };
            if (_port.Length > 0 && _state != EventCollectionState.Disconnected)
                state = $"{_port} · {state}";
            if (_startedAt is not { } start) return state;
            return state + " · " + UiText.Format("EventStatsPeriod",
                "Since {0:MM-dd HH:mm:ss} · Auto reconnects {1:N0}", start, _autoReconnects);
        }
    }

    public string Summary => _ungrouped == 0
        ? UiText.Format("EventStatsTotal", "{0:N0} total", _total)
        : UiText.Format("EventStatsOverflow", "{0:N0} total · {1:N0} ungrouped (row limit)", _total, _ungrouped);

    public int SortIndex
    {
        get => _sortIndex;
        set
        {
            if (value is not (0 or 1) || !SetProperty(ref _sortIndex, value)) return;
            _revision = -1;
            Refresh();
        }
    }

    internal void Refresh(EventCollectionState? state = null)
    {
        if (state is { } next && next != _state)
        {
            _state = next;
            OnPropertyChanged(nameof(Status));
        }
        if (_statistics.Read(_revision) is not { } snapshot) return;
        if (_port != snapshot.Port || _startedAt != snapshot.StartedAt || _autoReconnects != snapshot.AutoReconnects)
        {
            _port = snapshot.Port;
            _startedAt = snapshot.StartedAt;
            _autoReconnects = snapshot.AutoReconnects;
            OnPropertyChanged(nameof(Status));
        }
        var sorted = SortIndex == 0
            ? snapshot.Rows.OrderByDescending(row => row.Count).ThenByDescending(row => row.Latest)
            : snapshot.Rows.OrderByDescending(row => row.Latest).ThenByDescending(row => row.Count);
        Rows.ReplaceAll(sorted.ThenBy(row => row.Rule.Port, StringComparer.Ordinal)
            .ThenBy(row => row.Rule.Name, StringComparer.Ordinal)
            .Select(row => new EventStatisticsRow(row)));
        _revision = snapshot.Revision;
        _total = snapshot.Total;
        _ungrouped = snapshot.Ungrouped;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        ResetCommand.NotifyCanExecuteChanged();
    }
}

public sealed class EventStatisticsRow
{
    internal EventStatisticsRow(EventStatistics.Row row)
    {
        Port = row.Rule.Port;
        RuleName = row.Rule.Name;
        var mode = row.Rule.Mode == LogRuleMatchMode.Hex ? "HEX" : row.Rule.Regex ? "Regex" : "Terminal";
        var direction = row.Rule.Direction switch
        {
            EventMatchDirection.RxOnly => "RX",
            EventMatchDirection.TxOnly => "TX",
            _ => "RX/TX"
        };
        var matchCase = row.Rule.CaseSensitive ? " · Aa" : string.Empty;
        RuleDetail = $"{Port} · {RuleName} · {mode} · {direction}{matchCase} · {row.Rule.Keyword}";
        Count = row.Count.ToString("N0");
        First = FormatTime(row.First);
        Latest = FormatTime(row.Latest);
        Minimum = FormatInterval(row.Minimum, row.Rule.Mode);
        Average = FormatInterval(row.Average, row.Rule.Mode);
        Maximum = FormatInterval(row.Maximum, row.Rule.Mode);
    }

    public string Port { get; }
    public string RuleName { get; }
    public string RuleDetail { get; }
    public string Count { get; }
    public string First { get; }
    public string Latest { get; }
    public string Minimum { get; }
    public string Average { get; }
    public string Maximum { get; }

    private static string FormatTime(DateTimeOffset value) =>
        value.LocalDateTime.ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string FormatInterval(TimeSpan? interval, LogRuleMatchMode mode) => interval switch
    {
        null => "—",
        { Ticks: > 0 and < TimeSpan.TicksPerMicrosecond } value when mode == LogRuleMatchMode.Hex =>
            $"{value.TotalMilliseconds:0.####} ms",
        { TotalSeconds: < 1 } value => $"{value.TotalMilliseconds:0.###} ms",
        { TotalMinutes: < 1 } value => $"{value.TotalSeconds:0.###} s",
        { TotalDays: < 1 } value => value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture),
        { } value => value.ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture)
    };
}

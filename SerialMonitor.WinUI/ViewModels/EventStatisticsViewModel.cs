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
    private long _total;
    private long _ungrouped;
    private EventCollectionState _state;
    private string _port = string.Empty;
    private DateTimeOffset? _startedAt;
    private long _autoReconnects;
    private EventStatisticsRow[] _sourceRows = [];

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
        PublishRows(snapshot.Rows);
        _revision = snapshot.Revision;
        _total = snapshot.Total;
        _ungrouped = snapshot.Ungrouped;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        ResetCommand.NotifyCanExecuteChanged();
    }

    private void PublishRows(EventStatistics.Row[] source)
    {
        // Compare in collection order, before sorting by the latest hit. A
        // reset can reuse a slot for a different rule, so compare the full row.
        if (_sourceRows.Length != source.Length) Array.Resize(ref _sourceRows, source.Length);
        for (var i = 0; i < source.Length; i++)
            if (_sourceRows[i] is not { } previous || previous.Source != source[i])
                _sourceRows[i] = new EventStatisticsRow(source[i]);

        var sorted = _sourceRows.OrderByDescending(row => row.Source.Latest)
            .ThenByDescending(row => row.Source.Count)
            .ThenBy(row => row.Source.Rule.Port, StringComparer.Ordinal)
            .ThenBy(row => row.Source.Rule.Name, StringComparer.Ordinal).ToArray();
        // A sparse update should not rebuild the whole WinUI list. Publish
        // reorderings and large changes atomically to avoid transient duplicates.
        const int maxReplacements = 8;
        Span<int> changes = stackalloc int[maxReplacements];
        var count = 0;
        if (Rows.Count == sorted.Length)
        {
            for (var i = 0; i < sorted.Length; i++)
            {
                if (ReferenceEquals(Rows[i], sorted[i])) continue;
                if (count == maxReplacements || Rows[i].Source.Rule != sorted[i].Source.Rule)
                {
                    Rows.ReplaceAll(sorted);
                    return;
                }
                changes[count++] = i;
            }
            foreach (var index in changes[..count]) Rows[index] = sorted[index];
        }
        else Rows.ReplaceAll(sorted);
    }
}

public sealed class EventStatisticsRow
{
    internal EventStatisticsRow(EventStatistics.Row row)
    {
        Source = row;
        Port = row.Rule.Port;
        RuleName = row.Rule.Name;
        var mode = row.Rule.Mode == LogRuleMatchMode.Hex ? "HEX" : row.Rule.Regex ? "Regex" : "Terminal";
        var direction = row.Rule.Direction switch
        {
            EventMatchDirection.DeviceRx => "DEV RX",
            EventMatchDirection.ExternalTx => "EXT TX",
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

    internal EventStatistics.Row Source { get; }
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

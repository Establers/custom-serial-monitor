using Microsoft.UI.Xaml;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    private bool _showRequests;
    private ModbusRequestKey? _requestFilter;
    private long? _previousSelection;
    private DateTimeOffset _requestRefreshAt;
    private DateTimeOffset _pausedAt;
    private string _requestSummary = "";
    private bool _requestHistoryInterrupted;
    internal Func<long>? CurrentReceiveSession { private get; set; }
    internal TimeProvider RequestClock { get; init; } = TimeProvider.System;
    public BulkObservableCollection<ModbusRequestRow> RequestRows { get; } = new();
    public bool IsRequestSummary => SelectedViewIndex == 1 && _showRequests;
    public bool IsPacketList => !IsRequestSummary;
    public Visibility RequestSwitchVisibility => SelectedViewIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RequestSummaryVisibility => IsRequestSummary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PacketListVisibility => IsRequestSummary ? Visibility.Collapsed : PacketAnalysisVisibility;
    public Visibility PacketFilterVisibility => IsRequestSummary || _requestFilter.HasValue ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RequestFilterVisibility => !IsRequestSummary && _requestFilter.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RequestEmptyVisibility => RequestRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RequestSummary { get => _requestSummary; private set => SetProperty(ref _requestSummary, value); }
    public string RequestFilterLabel => _requestFilter is { } key ? ModbusRequestRow.Identify(key) : "";
    public string RequestHelp => UiText.Get("RequestHelp", "Last minute of retained traffic in the current capture segment. Includes matching exceptions. The mean uses timed normal replies only.");

    public void ShowRequests(bool show)
    {
        if (SelectedViewIndex != 1 || _showRequests == show) return;
        _showRequests = show;
        if (show)
        {
            _selectedFrame = null;
            Frames.Clear();
        }
        else RequestRows.Clear();
        NotifyRequestView();
        Refresh(force: true);
    }

    public void OpenRequest(ModbusRequestRow row)
    {
        if (!IsRequestSummary || !RequestRows.Contains(row)) return;
        if (!_requestFilter.HasValue) _previousSelection = _selectedId;
        _requestFilter = row.Key;
        _selectedId = null;
        Details = SelectionPrompt;
        ShowRequests(false);
        if (Frames.Count > 0) SelectFrame(Frames[^1]);
    }

    public void ClearRequestFilter()
    {
        if (!_requestFilter.HasValue) return;
        ResetRequestFilter();
        NotifyRequestView();
        Refresh(force: true);
    }

    private void ResetRequestFilter()
    {
        if (_requestFilter.HasValue)
        {
            _selectedId = _previousSelection;
            if (!_selectedId.HasValue) Details = SelectionPrompt;
        }
        _previousSelection = null;
        _requestFilter = null;
    }

    private void NotifyRequestView()
    {
        if (SelectedViewIndex != 1)
        {
            _showRequests = false;
            ResetRequestFilter();
            RequestRows.Clear();
        }
        OnPropertyChanged(nameof(IsPacketList));
        OnPropertyChanged(nameof(IsRequestSummary));
        OnPropertyChanged(nameof(PacketListVisibility));
        OnPropertyChanged(nameof(RequestSwitchVisibility));
        OnPropertyChanged(nameof(RequestSummaryVisibility));
        OnPropertyChanged(nameof(RequestFilterVisibility));
        OnPropertyChanged(nameof(RequestFilterLabel));
        OnPropertyChanged(nameof(PacketFilterVisibility));
    }

    private void CheckRequestHistory(ProtocolAnalysisSnapshot snapshot)
    {
        _requestHistoryInterrupted = snapshot.AwaitingNewSegment ||
            (_displaySource.Count > 0 && CurrentReceiveSession is { } current && _displaySource[^1].Session != current());
    }

    private IReadOnlyList<IProtocolFrame> RequestSource => _requestHistoryInterrupted ? Array.Empty<IProtocolFrame>() : _displaySource;

    // Drill-down temporarily scopes the existing packet list. Its ordinary filter and
    // selection are left intact, even if they would have excluded the other half of a pair.
    private IEnumerable<IProtocolFrame> DisplayPackets() => _requestFilter is { } key
        ? ModbusRequestActivity.SelectPackets(RequestSource, _requestRefreshAt, key)
        : _displaySource.Where(frame => _filter.ActiveCount == 0 || _filter.Matches(frame));

    private void UpdateRequestRows(DateTimeOffset at)
    {
        var groups = ModbusRequestActivity.Summarize(RequestSource, at);
        if (!TryPatchRequestRows(groups, at))
            RequestRows.ReplaceAll(groups.Select(group => CreateRequestRow(group, at)));
        RequestSummary = UiText.Format("RequestSummary", "Last minute · {0:N0} devices · {1:N0} requests",
            groups.Select(g => g.Key.Unit).Distinct().Count(), groups.Sum(g => g.Count));
        OnPropertyChanged(nameof(RequestEmptyVisibility));
    }

    private ModbusRequestRow CreateRequestRow(ModbusRequestActivity group, DateTimeOffset at)
    {
        var product = _monitorProducts.TryGetValue(group.Key.Unit, out var id) && _deviceCatalog.TryGetValue(id, out var found)
            ? found.Definition : null;
        return new(group, at, product);
    }

    // Both sequences are sorted by request key. Plan small edits before touching
    // the ListView. A large change uses a single reset instead of a stream of edits.
    private bool TryPatchRequestRows(ModbusRequestActivity[] groups, DateTimeOffset at)
    {
        if (RequestRows.Count == 0) return groups.Length == 0;
        if (groups.Length == 0) return false;
        Span<(int Index, bool Insert)> edits = stackalloc (int, bool)[16];
        int old = 0, next = 0, count = 0;
        while (old < RequestRows.Count || next < groups.Length)
        {
            var order = old == RequestRows.Count ? 1 : next == groups.Length ? -1 :
                RequestRows[old].Key.CompareTo(groups[next].Key);
            if (order != 0)
            {
                if (count == edits.Length) return false;
                edits[count++] = (next, order > 0);
            }
            if (order <= 0) old++;
            if (order >= 0) next++;
        }
        foreach (var (index, insert) in edits[..count])
        {
            if (insert) RequestRows.Insert(index, CreateRequestRow(groups[index], at));
            else RequestRows.RemoveAt(index);
        }
        for (int i = 0; i < groups.Length; i++) RequestRows[i].Update(groups[i], at);
        return true;
    }
}

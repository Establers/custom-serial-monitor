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
    private ModbusRequestWindow? _requestWindow;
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
        // Do not apply a click on the previous device to a replacement device
        // with the same ID and address, even between two display ticks.
        if (!IsDisplayPaused && RequestBoundaryChanged(Analyzer.Snapshot(includeFrames: false)))
        {
            Refresh(force: true);
            return;
        }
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
            _requestWindow = null;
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

    private bool RequestSourceInterrupted(ProtocolAnalysisSnapshot snapshot) =>
        snapshot.AwaitingNewSegment ||
        (_displaySource.Count > 0 && CurrentReceiveSession is { } current && _displaySource[^1].Session != current());

    private bool RequestBoundaryChanged(ProtocolAnalysisSnapshot snapshot) =>
        RequestSourceInterrupted(snapshot) != _requestHistoryInterrupted ||
        (snapshot.LatestCaptureSegment is long segment && _displaySource.Count > 0 &&
            _displaySource[^1] is ModbusRtuFrame last && last.CaptureSegment != segment);

    private void CheckRequestHistory(ProtocolAnalysisSnapshot snapshot)
    {
        _requestHistoryInterrupted = RequestSourceInterrupted(snapshot);
    }

    private IReadOnlyList<IProtocolFrame> RequestSource => _requestHistoryInterrupted ? Array.Empty<IProtocolFrame>() : _displaySource;

    private void UpdateRequestRows(DateTimeOffset at)
    {
        var groups = (_requestWindow ??= new()).Refresh(RequestSource, at);
        if (!TryPatchRequestRows(groups, at))
            RequestRows.ReplaceAll(groups.Select(group => CreateRequestRow(group, at)));
        int devices = 0, requests = 0, lastUnit = -1;
        foreach (var group in groups)
        {
            if (lastUnit != group.Key.Unit) devices++;
            lastUnit = group.Key.Unit;
            requests += group.Count;
        }
        RequestSummary = UiText.Format("RequestSummary", "Last minute · {0:N0} devices · {1:N0} requests",
            devices, requests);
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
    private bool TryPatchRequestRows(IReadOnlyList<ModbusRequestActivity> groups, DateTimeOffset at)
    {
        if (RequestRows.Count == 0) return groups.Count == 0;
        if (groups.Count == 0) return false;
        Span<(int Index, bool Insert)> edits = stackalloc (int, bool)[16];
        int old = 0, next = 0, count = 0;
        while (old < RequestRows.Count || next < groups.Count)
        {
            var order = old == RequestRows.Count ? 1 : next == groups.Count ? -1 :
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
        for (int i = 0; i < groups.Count; i++) RequestRows[i].Update(groups[i], at);
        return true;
    }
}

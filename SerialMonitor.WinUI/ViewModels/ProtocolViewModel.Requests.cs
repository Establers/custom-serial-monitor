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

    // Drill-down temporarily scopes the existing packet list. Its ordinary filter and
    // selection are left intact, even if they would have excluded the other half of a pair.
    private IEnumerable<IProtocolFrame> DisplayPackets() => _requestFilter is { } key
        ? ModbusRequestActivity.SelectPackets(_displaySource, _requestRefreshAt, key)
        : _displaySource.Where(frame => _filter.ActiveCount == 0 || _filter.Matches(frame));

    private void UpdateRequestRows(DateTimeOffset at)
    {
        var groups = ModbusRequestActivity.Summarize(_displaySource, at);
        var stable = groups.Length == RequestRows.Count;
        for (int i = 0; stable && i < groups.Length; i++) stable = RequestRows[i].Key == groups[i].Key;
        if (stable)
        {
            for (int i = 0; i < groups.Length; i++) RequestRows[i].Update(groups[i], at);
        }
        else
        {
            RequestRows.ReplaceAll(groups.Select(group =>
            {
                var product = _monitorProducts.TryGetValue(group.Key.Unit, out var id) && _deviceCatalog.TryGetValue(id, out var found)
                    ? found.Definition : null;
                return new ModbusRequestRow(group, at, product);
            }));
        }
        RequestSummary = UiText.Format("RequestSummary", "Last minute · {0:N0} devices · {1:N0} requests",
            groups.Select(g => g.Key.Unit).Distinct().Count(), groups.Sum(g => g.Count));
        OnPropertyChanged(nameof(RequestEmptyVisibility));
    }
}

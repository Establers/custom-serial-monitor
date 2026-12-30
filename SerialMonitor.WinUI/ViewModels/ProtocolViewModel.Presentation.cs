using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    private bool _changingViewSelection;
    private IReadOnlyList<ProtocolViewOption>? _presentationOptions;
    public Func<int, bool>? TryChangeRole { get; set; }
    private bool _sensorSelected;
    private ModbusSensorViewModel? _sensor;
    public ModbusSensorViewModel? Sensor
    {
        get => _sensor;
        set
        {
            if (ReferenceEquals(_sensor, value)) return;
            if (_sensor is not null) _sensor.PropertyChanged -= SensorChanged;
            _sensor = value;
            if (_sensor is not null) _sensor.PropertyChanged += SensorChanged;
            OnPropertyChanged();
            NotifyRoleAvailability();
        }
    }
    private void SensorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ModbusSensorViewModel.IsBusy)) { NotifyRoleAvailability(); NotifyWorkspaceHeader(); }
        else if (args.PropertyName is nameof(ModbusSensorViewModel.Status) or nameof(ModbusSensorViewModel.ProductSummary)
            or nameof(ModbusSensorViewModel.Feedback) or nameof(ModbusSensorViewModel.AvailabilityHint)) NotifyWorkspaceHeader();
    }
    public bool IsSensorSelected => SelectedProtocolIndex == 1 && _sensorSelected;
    public Microsoft.UI.Xaml.Visibility SensorVisibility => IsSensorSelected ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public string RoleHelp => SelectedViewIndex switch
    {
        1 => "TX는 PC 송신, RX는 수신한 요청·응답입니다. 수동 TX·시퀀스를 함께 쓸 수 있어요.",
        2 => "PC가 마스터로 장치에 요청을 보냅니다.",
        4 => "PC가 슬레이브로 요청에 응답합니다.",
        _ => "수동 TX와 시퀀스를 사용할 수 있어요."
    };
    public string RoleWarning => SelectedViewIndex switch
    {
        2 => "직접 시험 전 같은 버스의 다른 마스터를 중지하세요.",
        4 => "응답 시작 전 같은 ID의 실제 장치를 분리하세요.",
        _ => string.Empty
    };
    // The five objects and labels stay stable after the first binding read.
    // Update availability on the objects without replacing the ItemsSource.
    public IReadOnlyList<ProtocolViewOption> PresentationOptions => _presentationOptions ??=
    [
        new(DisabledLabel, IsProtocolSelectionEnabled),
        new(ModbusPacketViewLabel, IsModbusViewSelectionEnabled),
        new(ModbusReadWriteViewLabel, IsModbusViewSelectionEnabled),
        new("Modbus RTU · 장치 시뮬레이터", IsProtocolSelectionEnabled),
        new(MstpPacketViewLabel, IsProtocolSelectionEnabled)
    ];
    // Preserve internal role IDs while keeping all Modbus choices adjacent.
    public int SelectedPresentationIndex
    {
        get => SelectedViewIndex switch { 3 => 4, 4 => 3, var index => index };
        set => SelectedViewIndex = value switch { 3 => 4, 4 => 3, var index => index };
    }
    // Presentation indices are UI-only. Keep the analyzer's existing protocol
    // indices (off/Modbus/BACnet) independent from this combined menu.
    public int SelectedViewIndex
    {
        get => SelectedProtocolIndex switch { 1 => IsSensorSelected ? 4 : IsRegisterMonitorSelected ? 2 : 1, 2 => 3, _ => 0 };
        set
        {
            if (value is < 0 or > 4 || value == SelectedViewIndex) { NotifyViewSelection(); return; }
            if (!IsProtocolSelectionEnabled || TryChangeRole?.Invoke(value) == false) { NotifyViewSelection(); return; }
            var returningFromSensor = IsSensorSelected && value == 1;
            var protocol = value == 3 ? 2 : value > 0 ? 1 : 0;
            if (!IsProtocolSelectionEnabled && protocol != SelectedProtocolIndex)
            {
                NotifyViewSelection();
                return;
            }
            _changingViewSelection = true;
            try
            {
                SelectedProtocolIndex = protocol;
                if (SelectedProtocolIndex == protocol) { _sensorSelected = value == 4; IsRegisterMonitorSelected = value == 2; }
            }
            finally
            {
                _changingViewSelection = false;
                NotifyViewSelection();
                if (_isVisible && returningFromSensor && SelectedViewIndex == 1) Refresh(force: true);
            }
        }
    }

    public bool IsModbusViewSelectionEnabled => IsProtocolSelectionEnabled;
    public string ViewSelectionLabel => UiText.Get("ProtocolViewSelection", "Protocol and view");
    public string MoreActionsLabel => UiText.Get("ProtocolMoreActions", "More actions");
    public string ModbusPacketViewLabel => "Modbus RTU · 통신 모니터링";
    public string ModbusReadWriteViewLabel => "Modbus RTU · 장치 직접 시험";
    public string MstpPacketViewLabel => UiText.Get("ProtocolMstpPacketView", "BACnet MS/TP · Packet analysis");

    private bool ShowModbusHeader => RegisterMonitorVisibility == Microsoft.UI.Xaml.Visibility.Visible || Modbus?.IsBusy == true;
    public string WorkspaceHeader => IsSensorSelected && Sensor is { } simulator ? simulator.HeaderText : ShowModbusHeader && Modbus is { } model
        ? $"{model.Status} · {model.RequestSummary}" : IsRequestSummary ? Activity : $"{Activity} · {RetainedSummary}";
    public string WorkspaceHeaderHelp => IsSensorSelected || ShowModbusHeader ? WorkspaceHeader : Status;

    // RefreshAvailability also runs on every settings edit. Busy state only
    // affects enablement, not the selected role or its WinUI tooltip.
    private void NotifyRoleAvailability()
    {
        OnPropertyChanged(nameof(IsProtocolSelectionEnabled));
        OnPropertyChanged(nameof(IsModbusViewSelectionEnabled));
        if (_presentationOptions is { } options)
        {
            options[0].IsEnabled = IsProtocolSelectionEnabled;
            options[1].IsEnabled = IsModbusViewSelectionEnabled;
            options[2].IsEnabled = IsModbusViewSelectionEnabled;
            options[3].IsEnabled = IsProtocolSelectionEnabled;
            options[4].IsEnabled = IsProtocolSelectionEnabled;
        }
    }

    private void NotifyViewSelection()
    {
        if (_changingViewSelection) return;
        NotifyRequestView();
        OnPropertyChanged(nameof(SelectedViewIndex));
        OnPropertyChanged(nameof(SelectedPresentationIndex));
        OnPropertyChanged(nameof(SensorVisibility));
        OnPropertyChanged(nameof(PacketAnalysisVisibility));
        OnPropertyChanged(nameof(RoleHelp));
        OnPropertyChanged(nameof(RoleWarning));
        OnPropertyChanged(nameof(DeviceDefinitionsVisibility));
        EnsureMonitorProductsLoaded();
        UpdateMonitorValues();
        NotifyWorkspaceHeader();
    }

    private void NotifyWorkspaceHeader()
    {
        OnPropertyChanged(nameof(WorkspaceHeader));
        OnPropertyChanged(nameof(WorkspaceHeaderHelp));
    }
}

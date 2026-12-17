using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    internal SerialTabGroup? TabGroup { get; set; }
    internal SerialTabSettings? SerialTab { get; set; }
    internal bool TabReady { get; private set; }
    private volatile bool _autoTriggersArmed;
    internal bool AutoTriggersArmed { get => _autoTriggersArmed; set => _autoTriggersArmed = value; }
    private string? _openingSerialPort;
    internal string? OpeningSerialPort
    {
        get => _openingSerialPort;
        private set => SetProperty(ref _openingSerialPort, value);
    }
    internal int ConnectionRevision { get; private set; }
    internal bool ResetPending => _profileReset.Pending;
    private SerialTabSettings? _tabBeforeReset;
    private long _lastTabEventTotal;
    internal long TabEventTotal => _eventDetector.Statistics.Total;
    internal bool PortFaulted => _serialService.ConnectionState == SerialConnectionState.Faulted;
    internal string TabPort => OpeningSerialPort ?? (IsConnected || IsAutoReconnectRunning
        ? _lastSuccessfulSerialSettings?.PortName ?? SelectedActualPortName : SelectedActualPortName);
    internal UiSettings DisplayPreferences => _currentUiSettings;
    internal string TabLabel => string.Join(" · ", new[] { SerialTab?.Alias, TabPort }
        .Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } label ? label : "새 탭";

    internal List<string> ActiveJobs()
    {
        List<string> jobs = [];
        if (IsConnected) jobs.Add("포트 연결");
        else if (OpeningSerialPort is not null) jobs.Add("포트 연결 시도");
        if (IsAutoReconnectRunning) jobs.Add("자동 재연결");
        if (_logHistoryExportTask is { IsCompleted: false }) jobs.Add("로그 내보내기");
        if (IsSequenceRunning) jobs.Add($"시퀀스({RunningSequenceName})");
        if (FileLoggingEnabled || _fileLogWriter.State == FileLogWriterState.Running) jobs.Add("파일 기록");
        if (IsBridgeActive || IsBridgeStarting) jobs.Add("COM 브리지");
        if (Modbus?.IsBusy == true) jobs.Add("Modbus 장치 직접 시험");
        if (Sensor?.IsBusy == true) jobs.Add("Modbus 시뮬레이터 응답");
        if (IsAutomationBusy) jobs.Add("외부 제어");
        if (_captures?.SnapshotActiveAcceptedBytes() >= 0) jobs.Add("수신 캡처");
        if (IsMockStressRunning) jobs.Add("모의 수신 시험");
        if (IsBusy && jobs.Count == 0) jobs.Add("작업 진행 중");
        return jobs;
    }

    internal void PeerConnectionChanged()
    {
        if (IsShuttingDown || IsConnected) return;
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(CompactConnectionStatusText));
        NotifyConnectionSelectionCommandState();
    }

    internal string? PortSetupError(string? displayName, bool newTab)
    {
        var port = GetActualPortName(displayName);
        if (port is null) return null;
        if (!IsMockPortName(port) && TabGroup?.PortOwner(newTab ? null : this, port) is { } owner)
            return UiText.Format("TabPortInUse", "{0} is in use by {1}.", port, owner.TabLabel);
        return _lastAvailableActualPorts.Contains(port)
            ? null : UiText.Format("TabPortMissing", "{0} is unavailable. Select another port.", port);
    }

    private MainViewModel? OtherPortOwner => TabGroup is not null &&
        !string.IsNullOrWhiteSpace(SelectedActualPortName) && !CurrentPortIsMock
            ? TabGroup.PortOwner(this, SelectedActualPortName) : null;

    private void EnsurePortAvailable(string port)
    {
        if (TabGroup is null || IsMockPortName(port)) return;
        if (TabGroup.PortOwner(this, port) is { } owner)
            throw new InvalidOperationException($"{port} · {owner.TabLabel} 탭에서 사용 중입니다.");
    }

    internal SerialTabSettings SnapshotTab(AppProfile? local = null)
    {
        // Another tab's save, close or shutdown must not commit this tab's preview.
        if (local is null && ResetPending && _tabBeforeReset is not null) return _tabBeforeReset;
        if (!TabReady) return SerialTab!;
        var snapshot = SerialTabSettings.Capture(local ?? CreateProfileFromCurrentState(), SerialTab);
        snapshot.ProtocolRole = Protocol.SelectedViewIndex;
        snapshot.SensorProductId = Sensor?.SelectedProduct?.Id ?? Sensor?.InitialProductId;
        return snapshot;
    }

    private AppProfile ApplicationSnapshot()
    {
        if (TabGroup?.SequenceWritePending == true)
            throw new InvalidOperationException("다른 탭에서 시퀀스를 저장하고 있습니다. 잠시 후 다시 저장하세요.");
        var local = CreateProfileFromCurrentState();
        return TabGroup?.Compose(this, local) ?? local;
    }

    private void LoadTabOrProfile(AppProfile profile)
    {
        if (TabGroup is null) { ApplyProfile(profile); return; }
        TabReady = false;
        try
        {
            var tab = profile.SerialTabs?.FirstOrDefault(t => t.Id == SerialTab!.Id);
            SerialTab = tab ?? _tabBeforeReset ?? SerialTab;
            // Discarding one tab's reset must not undo unsaved edits made in its peers.
            if (!ResetPending) TabGroup.Reload(this, profile);
            ApplyProfile(SerialTab!.Expand(TabGroup.Library));
            Protocol.SelectedViewIndex = SerialTab.ProtocolRole;
            if (Sensor is not null) Sensor.InitialProductId = SerialTab.SensorProductId;
            _tabBeforeReset = null;
        }
        finally { TabReady = true; }
        WindowAlias = SerialTab!.Alias;
        TabGroup.SynchronizeDisplay(this);
    }

    private void PreviewTabReset(AppProfile defaults)
    {
        if (SerialTab is null || TabGroup is null) { ApplyProfile(defaults); return; }
        _tabBeforeReset = SerialTab;
        // Reset the local choices to the shared defaults, keeping a separate working
        // copy so changing a switch cannot mutate the pre-reset profile.
        defaults.LogRules = TabGroup.Library.LogRules;
        SerialTab = SerialTabSettings.Capture(defaults, _tabBeforeReset);
        TabReady = false;
        try { ApplyProfile(SerialTab.Expand(TabGroup.Library)); }
        finally { TabReady = true; }
        TabGroup.Rebalance();
    }

    internal void UpdateRuleOptionsInTab(LogRule rule)
    {
        if (SerialTab is not { } tab) return;
        tab.RuleOptions[rule.TabRuleId] = TabRuleOptions.From(rule);
        if (rule.Enabled) tab.DisabledRules.Remove(rule.TabRuleId);
        else tab.DisabledRules.Add(rule.TabRuleId);
        if (!string.IsNullOrWhiteSpace(rule.TriggerSequenceName)) AutoTriggersArmed = false;
        ApplyLogRuleChanges("이 탭의 룰 설정을 변경했습니다.", publish: false);
    }

    internal void ApplyTabLibrary(AppProfile library, LibraryPart part)
    {
        if (SerialTab is not { } tab || IsShuttingDown) return;
        if (part.HasFlag(LibraryPart.Commands))
        {
            var selected = SelectedSavedCommand?.Name;
            Commands.SavedCommands.Clear();
            foreach (var c in library.SavedCommands)
                Commands.SavedCommands.Add(CloneTxCommand(c));
            SelectedSavedCommand = Commands.SavedCommands.FirstOrDefault(c => c.Name == selected)
                ?? Commands.SavedCommands.FirstOrDefault();
            NotifyCommandEditorStateChanged();
        }
        if (part.HasFlag(LibraryPart.Sequences))
        {
            var selected = SelectedCommandSequence?.Name;
            CommandSequences.Clear();
            foreach (var s in library.CommandSequences)
                CommandSequences.Add(CloneCommandSequence(s));
            SelectedCommandSequence = CommandSequences.FirstOrDefault(s => s.Name == selected)
                ?? CommandSequences.FirstOrDefault();
            SelectedCommandSequenceStep = SelectedCommandSequence?.Steps.FirstOrDefault();
            NotifyCommandSequenceStateChanged();
        }
        if (part.HasFlag(LibraryPart.Rules))
        {
            var selected = SelectedLogRule?.TabRuleId;
            LogRules.Clear();
            foreach (var rule in tab.Rules(library.LogRules)) LogRules.Add(rule);
            SelectedLogRule = LogRules.FirstOrDefault(r => r.TabRuleId == selected) ?? LogRules.FirstOrDefault();
            ApplyLogRuleChanges("공통 룰을 반영했습니다.", publish: false);
        }
        NotifyCommandStates();
    }

    internal void ApplyCommonDisplay(MainViewModel source)
    {
        SelectedAppTheme = source.SelectedAppTheme;
        SelectedXtermFontOption = source.SelectedXtermFontOption;
        XtermFontSize = source.XtermFontSize;
        SelectedTimestampDisplayFormatOption = source.SelectedTimestampDisplayFormatOption;
        ShowTimestampInLogView = source.ShowTimestampInLogView;
        ShowRxTxDirectionPrefixInLogView = source.ShowRxTxDirectionPrefixInLogView;
        LogMemoryBudgetMiB = source.LogMemoryBudgetMiB;
        SerialTabSettings.CopyCommonSettings(source.DisplayPreferences, _currentUiSettings);
        NotifyBackgroundPresetPropertiesChanged();
    }

    internal ModbusTemplate ExportModbusTemplate() => new()
    {
        Groups = Modbus?.CreatePersistablePollingSettingsSnapshot()?.Clone(),
        Commands = Modbus?.CreatePersistableCommandSettingsSnapshot()?.Clone()
    };

    internal void ImportModbusTemplate(ModbusTemplate template)
    {
        if (IsModbusBusy || IsAutomationBusy || IsShuttingDown) return;
        Modbus?.ApplySavedPollingSettings(template.Groups?.Clone());
        Modbus?.ApplySavedCommandSettings(template.Commands?.Clone());
    }
}

using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ModbusRtuViewModel : ViewModelBase
{
    private readonly IModbusRtuMonitorService _service;
    private readonly Func<bool> _canStart;
    private readonly Func<Task> _saveSettings;
    private readonly Action _stateChanged;
    private readonly Func<string>? _availabilityReason;
    private bool _operationAdmitted, _writeAdmitted, _stopRequested, _selectionChangedDuringWrite;
    private string _unit = "1", _address = "0", _quantity = "10", _interval = "1000", _timeout = "1000", _scale = "1";
    private int _functionIndex = 2, _formatIndex;
    private bool _swapBytes, _swapWords;
    private string _status = "", _error = "", _statistics = "", _writeAddress = "0", _writeValues = "";
    private ModbusRegisterRow? _selectedRow;
    private ModbusMonitorSettings? _displaySettings;
    private ModbusMonitorSettings _lastPersistableSettings = new();
    private long _lastRevision = long.MinValue;
    private bool _lastBusy;
    private long _lastAgeSecond = long.MinValue;
    private string? _lastServiceError;

    public ModbusRtuViewModel(IModbusRtuMonitorService service, Func<bool> canStart, Func<Task> saveSettings, Action stateChanged, Func<string>? availabilityReason = null)
    {
        _service = service;
        _canStart = canStart;
        _saveSettings = saveSettings;
        _stateChanged = stateChanged;
        _availabilityReason = availabilityReason;
        StartCommand = new AsyncRelayCommand(() => RunAsync(true), CanStartPolling);
        ReadOnceCommand = new AsyncRelayCommand(() => RunAsync(false), CanReadSelected);
        StopCommand = new AsyncRelayCommand(StopAsync, () => IsBusy && !_stopRequested);
        WriteCommand = new AsyncRelayCommand(WriteAsync, CanWrite);
        ExecuteCommand = new AsyncRelayCommand(ExecuteSelectedCommandAsync, CanExecuteSelectedCommand);
        SaveSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, () => !IsBusy && !_writeAdmitted);
        Status = T("Ready", "Ready to read");
        Refresh();
    }

    private static string T(string key, string fallback) => UiText.Get("ModbusMonitor" + key, fallback);
    public string TabTitle => "Modbus RTU";
    public string StartLabel => _pollingSettings is null ? T("Start", "Start automatic reading")
        : UiText.Format("ModbusPollingStartCount", "Auto read ({0} groups)", EnabledGroupCount);
    public string StopLabel => T("Stop", "Stop reading");
    public string ReadOnceLabel => _pollingSettings is null ? T("ReadOnce", "Read current values") : P("ReadSelected", "Read selected group");
    public string SettingsLabel => T("Settings", "Read settings");
    public string SaveLabel => T("Save", "Save settings for next time");
    public string UnitLabel => T("Unit", "Unit ID (1–247)");
    public string FunctionLabel => T("Function", "Data area");
    public string AddressLabel => T("Address", "Start address (base 0)");
    public string QuantityLabel => T("Quantity", "Number to read");
    public string IntervalLabel => T("Interval", "Read interval (ms)");
    public string TimeoutLabel => T("Timeout", "Response timeout (ms)");
    public string FormatLabel => T("Format", "Display type");
    public string ScaleLabel => T("Scale", "Display multiplier");
    public string SwapBytesLabel => T("SwapBytes", "Swap bytes");
    public string SwapWordsLabel => T("SwapWords", "Swap words (32-bit)");
    public string SetupHelp => T("SetupHelp", "After changing the read settings, read current values to see the new range. Save settings to reuse them next time.");
    public string OwnershipHelp => T("OwnershipHelp", "You can write values here while automatic reading runs. Stop reading before using manual TX, sequences or the bridge.");
    public string RawLabel => T("Raw", "Raw HEX");
    public string ValueLabel => T("Value", "Value");
    public string StateLabel => T("State", "State");
    public string UpdatedLabel => T("Updated", "Last response");
    public string TableAddressLabel => T("TableAddress", "Address (base 0)");
    public string EmptyHelp => NeedsPollingGroup ? P("EmptyGroupsHelp", "Choose a read group above, or add a device ID and address range in Read groups.")
        : UiText.Format("ModbusMonitorEmpty", "Set the device ID, address and count, then choose {0}.", ReadOnceLabel);
    public string WriteLabel => T("Write", "Write to device and verify");
    public string WriteEditorLabel => T("WriteEditor", "Write values…");
    public string WriteAddressLabel => T("WriteAddress", "Write address (base 0)");
    public string WriteValuesLabel => WriteModeIndex == 1 ? T("WriteItemValue", "Item value or value name") : IsCoilFunction ? T("WriteCoils", "Values to write (0=OFF / 1=ON)") : T("WriteRegisters", "Numbers to write (0–65535 / 0x HEX)");
    public string WriteHelp => WriteModeIndex == 1 ? T("WriteItemHelp", "Enter the selected item value in its display units. Its type and multiplier determine the raw numbers. Check the preview before writing. A readback verifies the result; writes are never retried automatically.") : T("WriteHelp", "Select a row or enter an address in the read range. Separate multiple raw values with spaces or commas. Each write is read back for verification and is never retried automatically.");
    public string ReadOnlyHelp => T("ReadOnly", "This data area is read-only. To write, select 01 Coils or 03 Holding registers in Read settings.");
    public string WriteAvailabilityHelp => IsWritableFunction ? WriteHelp : ReadOnlyHelp;
    public bool IsWriteEditorEnabled => !_writeAdmitted && !_commandAdmitted && !_stopRequested;
    public IReadOnlyList<string> Functions { get; } = ["01 · Coils", "02 · Discrete inputs", "03 · Holding registers", "04 · Input registers"];
    public IReadOnlyList<string> Formats { get; } = ["UInt16", "Int16", "UInt32", "Int32", "Float32"];
    public ObservableCollection<ModbusRegisterRow> Rows { get; } = [];
    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand ReadOnceCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand WriteCommand { get; }
    public AsyncRelayCommand SaveSettingsCommand { get; }
    public bool IsBusy => _operationAdmitted || _writeAdmitted || _commandAdmitted || _service.IsBusy;
    public bool IsSettingsEnabled => !IsBusy && !_writeAdmitted;
    public bool IsTargetSettingsEnabled => IsSettingsEnabled && !NeedsPollingGroup;
    public bool IsCoilFunction => FunctionIndex is 0 or 1;
    public bool IsRegisterFunction => !IsCoilFunction;
    public bool IsWritableFunction => FunctionIndex is 0 or 2;
    public bool IsWordSwapEnabled => IsTargetSettingsEnabled && IsRegisterFunction && FormatIndex >= 2;
    public string AvailabilityText => !IsBusy && !_canStart() ? _availabilityReason?.Invoke() ?? T("Busy", "Connect the device and stop sequences, automation and the bridge before starting Modbus.") : "";
    public Visibility AvailabilityVisibility => AvailabilityText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RowsVisibility => Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ErrorVisibility => Error.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility WriteVisibility => IsWritableFunction ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReadOnlyVisibility => IsWritableFunction ? Visibility.Collapsed : Visibility.Visible;
    public string Status { get => _commandOwnsHeader && !_stopRequested && CommandStatus.Length > 0 ? CommandStatus : _status; private set => SetProperty(ref _status, value); }
    public string Error { get => _error; private set { if (SetProperty(ref _error, value)) { OnPropertyChanged(nameof(ErrorVisibility)); NotifyMonitorSummary(); } } }
    public string Statistics { get => _statistics; private set { if (SetProperty(ref _statistics, value)) NotifyMonitorSummary(); } }
    public string RequestSummary => _commandOwnsHeader ? _commandTargetSummary : TargetSettingsSummary;
    public string UnitText { get => _unit; set => SetSetting(ref _unit, value, nameof(UnitText)); }
    public string AddressText { get => _address; set => SetSetting(ref _address, value, nameof(AddressText)); }
    public string QuantityText { get => _quantity; set => SetSetting(ref _quantity, value, nameof(QuantityText)); }
    public string IntervalText { get => _interval; set => SetSetting(ref _interval, value, nameof(IntervalText)); }
    public string TimeoutText { get => _timeout; set => SetSetting(ref _timeout, value, nameof(TimeoutText)); }
    public string ScaleText { get => _scale; set => SetSetting(ref _scale, value, nameof(ScaleText)); }
    public string WriteAddressText { get => _writeAddress; set { if (!_writeAdmitted && SetProperty(ref _writeAddress, value ?? "")) { ClearWriteFeedback(); NotifyWritePresentation(); } } }
    public string WriteValuesText { get => _writeValues; set { if (!_writeAdmitted && SetProperty(ref _writeValues, value ?? "")) { ClearWriteFeedback(); NotifyWritePresentation(); } } }
    public int FunctionIndex
    {
        get => _functionIndex;
        set
        {
            if ((!IsSettingsEnabled && !_loadingPollingGroup) || value is < 0 or > 3 || !SetProperty(ref _functionIndex, value)) return;
            SettingsChanged(resetWriteDraft: true);
            foreach (var name in new[] { nameof(IsCoilFunction), nameof(IsRegisterFunction), nameof(IsWritableFunction), nameof(WriteVisibility), nameof(ReadOnlyVisibility), nameof(WriteValuesLabel), nameof(IsWordSwapEnabled), nameof(WriteAvailabilityHelp) }) OnPropertyChanged(name);
        }
    }
    public int FormatIndex
    {
        get => _formatIndex;
        set { if ((IsSettingsEnabled || _loadingPollingGroup) && value is >= 0 and <= 4 && SetProperty(ref _formatIndex, value)) { SettingsChanged(); OnPropertyChanged(nameof(IsWordSwapEnabled)); } }
    }
    public bool SwapBytes { get => _swapBytes; set { if ((IsSettingsEnabled || _loadingPollingGroup) && SetProperty(ref _swapBytes, value)) SettingsChanged(); } }
    public bool SwapWords { get => _swapWords; set { if ((IsSettingsEnabled || _loadingPollingGroup) && SetProperty(ref _swapWords, value)) SettingsChanged(); } }
    public ModbusRegisterRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            // A delayed selection may refer to the previous group, even at the same address.
            if (value is not null && !Rows.Contains(value)) return;
            if (!SetProperty(ref _selectedRow, value)) return;
            if (_writeAdmitted) { _selectionChangedDuringWrite = true; NotifyWritePresentation(); return; }
            ClearWriteFeedback();
            SynchronizeSelectedRowEditor();
        }
    }

    private void SynchronizeSelectedRowEditor()
    {
        if (_selectedRow is not { } row) return;
        var address = row.Address.ToString(CultureInfo.InvariantCulture);
        var text = WriteModeIndex == 1 ? row.EngineeringValueText : row.RawValues is { Length: > 0 } values ? string.Join(" ", values.Select(v => v.ToString(CultureInfo.InvariantCulture))) : "";
        var addressChanged = _writeAddress != address;
        var valuesChanged = _writeValues != text;
        // Publish the editor as a consistent address/value pair, including when
        // completing a write while the public editor setters remain locked.
        _writeAddress = address;
        _writeValues = text;
        if (addressChanged) OnPropertyChanged(nameof(WriteAddressText));
        if (valuesChanged) OnPropertyChanged(nameof(WriteValuesText));
        NotifyWritePresentation();
    }

    private void SetSetting(ref string field, string? value, string property)
    {
        if ((IsSettingsEnabled || _loadingPollingGroup) && SetProperty(ref field, value ?? "", property))
            SettingsChanged(resetWriteDraft: property is nameof(UnitText) or nameof(AddressText) or nameof(QuantityText));
    }
    private void SettingsChanged(bool resetWriteDraft = false)
    {
        ClearWriteFeedback();
        ReleaseCommandHeader();
        _settingsRevision++;
        // Until the next explicit read, old service values must not acquire new addresses or formats.
        _displaySettings = null;
        if (Rows.Count > 0) { Rows.Clear(); SelectedRow = null; OnPropertyChanged(nameof(EmptyVisibility)); }
        if (resetWriteDraft)
        {
            // An explicit target edit must not carry a prior device's write
            // value into the new area. Timing/display edits keep the draft.
            WriteValuesText = "";
            WriteAddressText = AddressText;
        }
        Status = T("Ready", "Ready to read");
        Statistics = "";
        _lastServiceError = null;
        Error = "";
        OnPropertyChanged(nameof(RequestSummary));
        OnPropertyChanged(nameof(TargetSettingsSummary));
        NotifyReadPresentation();
        NotifyWritePresentation();
        RefreshAvailability();
    }
    private bool CanRun() => !IsBusy && !_writeAdmitted && _canStart();
    private bool CanWrite() => !_writeAdmitted && !_commandAdmitted && !_stopRequested && IsWritableFunction && CanWriteSelectedGroup() && (_service.GetSnapshot().IsPolling || CanRun());

    public ModbusMonitorSettings CreateSettingsSnapshot() => BuildSettings(validateItems: true);

    public ModbusMonitorSettings CreateItemEditorSettings() => BuildSettings(validateItems: false);

    private ModbusMonitorSettings BuildSettings(bool validateItems)
    {
        if (_pollingSettings is not null && SelectedPollingGroup?.Definition is null)
            throw new ArgumentException(P("SelectGroup", "Select a read group"));
        if (_pollingSettings?.HasInvalidMetadata == true || SelectedPollingGroup?.Definition?.HasInvalidMetadata == true)
            throw new ArgumentException(P("InvalidGroup", "Correct the imported group metadata in Polling groups before transmitting."));
        if (!TryNumber(UnitText, out var unit) || !TryNumber(AddressText, out var address) || !TryNumber(QuantityText, out var quantity) ||
            !int.TryParse(IntervalText, NumberStyles.None, CultureInfo.InvariantCulture, out var interval) ||
            !int.TryParse(TimeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout))
            throw new ArgumentException(T("InvalidNumbers", "Enter complete non-negative numbers. Unit ID, address and quantity also accept 0x HEX."));
        if (!double.TryParse(ScaleText, NumberStyles.Float, CultureInfo.CurrentCulture, out var scale) &&
            !double.TryParse(ScaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out scale))
            throw new ArgumentException(T("InvalidScale", "Enter a finite display multiplier, for example 1 or 0.1."));
        var result = new ModbusMonitorSettings { UnitId = unit, Function = (byte)(FunctionIndex + 1), Address = address, Quantity = quantity,
            IntervalMs = interval, TimeoutMs = timeout, ValueType = (ModbusValueType)FormatIndex, Scale = scale, SwapBytes = SwapBytes, SwapWords = SwapWords,
            Items = CloneItemDefinitions(_itemDefinitions) };
        try
        {
            if (validateItems)
            {
                result.Validate();
                if (_pollingSettings is not null)
                {
                    var workspace = _pollingSettings.Clone();
                    var selectedIndex = SelectedPollingGroup is null ? -1 : PollingGroups.IndexOf(SelectedPollingGroup);
                    if (selectedIndex >= 0 && workspace.Groups is not null && selectedIndex < workspace.Groups.Count && workspace.Groups[selectedIndex] is { } group)
                        group.Settings = result.Clone();
                    workspace.Validate();
                }
            }
            else { var baseSettings = result.Clone(); baseSettings.Items = []; baseSettings.Validate(); }
        }
        catch (ArgumentException ex) { throw new ArgumentException(T("InvalidSettings", "Check ID 1–247, address 0–65535, quantity 1–125 registers / 1–2000 bits, address range, interval 100–60000 ms, timeout 100–10000 ms and a finite multiplier."), ex); }
        return result;
    }

    public ModbusMonitorSettings CreatePersistableSettingsSnapshot()
    {
        try { _lastPersistableSettings = CreateSettingsSnapshot(); }
        catch (ArgumentException) { }
        return _lastPersistableSettings.Clone();
    }

    public void ApplySettings(ModbusMonitorSettings? settings)
    {
        if (!_loadingPollingGroup && (IsBusy || _writeAdmitted)) throw new InvalidOperationException(T("StopBeforeSettings", "Stop Modbus before loading settings."));
        if (!_loadingPollingGroup) ResetPollingContext();
        var copy = settings?.Clone() ?? new();
        _itemDefinitions = CloneItemDefinitions(copy.Items);
        _lastPersistableSettings = copy.Clone();
        UnitText = copy.UnitId.ToString(CultureInfo.InvariantCulture);
        // Preserve the complete saved target for correction; loading never transmits.
        // An unsupported function has no editable target and is reported explicitly.
        _functionIndex = copy.Function is >= 1 and <= 4 ? copy.Function - 1 : -1;
        OnPropertyChanged(nameof(FunctionIndex));
        foreach (var name in new[] { nameof(IsCoilFunction), nameof(IsRegisterFunction), nameof(IsWritableFunction), nameof(WriteVisibility), nameof(ReadOnlyVisibility), nameof(WriteValuesLabel), nameof(WriteAvailabilityHelp) }) OnPropertyChanged(name);
        AddressText = copy.Address.ToString(CultureInfo.InvariantCulture);
        QuantityText = copy.Quantity.ToString(CultureInfo.InvariantCulture);
        IntervalText = copy.IntervalMs.ToString(CultureInfo.InvariantCulture);
        TimeoutText = copy.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        _formatIndex = Enum.IsDefined(copy.ValueType) ? (int)copy.ValueType : -1;
        OnPropertyChanged(nameof(FormatIndex));
        ScaleText = copy.Scale.ToString("G17", CultureInfo.CurrentCulture);
        SwapBytes = copy.SwapBytes;
        SwapWords = copy.SwapWords;
        SettingsChanged(resetWriteDraft: true);
        Status = T("Ready", "Ready to read");
        try { copy.Validate(); }
        catch (ArgumentException) { Error = T("InvalidSettings", "Check ID 1–247, address 0–65535, quantity 1–125 registers / 1–2000 bits, address range, interval 100–60000 ms, timeout 100–10000 ms and a finite multiplier."); }
    }

    public async Task RunAsync(bool repeat)
    {
        if (repeat && _pollingSettings is not null) { await RunPollingGroupsAsync(); return; }
        if (!repeat && !CanReadSelected()) { Error = P("SelectGroup", "Select a read group"); return; }
        if (!CanRun()) { Error = T("Busy", "Connect the device and stop sequences, automation and the bridge before starting Modbus."); return; }
        ModbusMonitorSettings settings;
        try { settings = CreateSettingsSnapshot(); }
        catch (ArgumentException ex) { Error = ModbusInputMessages.Describe(ex); return; }
        CaptureSelectedGroupDraft(strict: false);
        var singleGroupId = SelectedPollingGroup?.Id;
        PrepareSingleGroupOperation(singleGroupId);
        ReleaseCommandHeader();
        _operationAdmitted = true;
        Error = "";
        _lastPersistableSettings = settings.Clone();
        _displaySettings = null;
        RebuildRows(settings);
        _lastRevision = long.MinValue;
        PublishAvailability();
        try
        {
            // A returned task confirms admission: the concrete service has
            // already published this request's snapshot before returning it.
            var running = _service.RunAsync(settings, repeat, CancellationToken.None);
            _singleGroupId = singleGroupId;
            _displaySettings = settings;
            await running;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error = ex.Message; RuntimeDiagnostics.RecordError("ModbusMonitor.Run", ex); }
        finally { _operationAdmitted = false; Refresh(); PublishAvailability(); }
    }

    public async Task StopAsync()
    {
        _stopRequested = true;
        Status = T("Stopping", "Stopping reading");
        RefreshAvailability();
        try { await _service.StopAsync(); }
        catch (Exception ex) { Error = ex.Message; RuntimeDiagnostics.RecordError("ModbusMonitor.Stop", ex); }
        finally { _stopRequested = false; _lastRevision = long.MinValue; Refresh(); NotifyCommandHeader(); PublishAvailability(); }
    }

    public async Task SaveSettingsAsync()
    {
        if (!IsSettingsEnabled) return;
        try
        {
            if (_pollingSettings is not null)
            {
                CaptureSelectedGroupDraft(strict: true);
                _pollingSettings.Validate();
                await _saveSettings();
            }
            else { var settings = CreateSettingsSnapshot(); await _saveSettings(); _lastPersistableSettings = settings; }
            ReleaseCommandHeader();
            Error = ""; Status = T("Saved", "Settings saved in the app profile");
        }
        catch (Exception ex) { Error = ex.Message; RuntimeDiagnostics.RecordError("ModbusMonitor.Save", ex); }
    }

    public async Task WriteAsync()
    {
        if (!CanWrite())
        {
            Error = T("WriteUnavailable", "Writing is available for FC01 and FC03 when this connection is free or polling here.");
            if (!_writeAdmitted) RejectWriteFeedback(Error);
            return;
        }
        ModbusMonitorSettings settings;
        int address;
        ushort[] values;
        try
        {
            settings = CreateSettingsSnapshot();
            (address, values) = BuildWriteValues(settings);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Error = ModbusInputMessages.Describe(ex);
            RejectWriteFeedback(Error);
            return;
        }
        CaptureSelectedGroupDraft(strict: false);
        var groupId = SelectedPollingGroup?.Id;
        var groupWrite = _groupRunAdmitted;
        if (!groupWrite) PrepareSingleGroupOperation(groupId);
        ReleaseCommandHeader();
        _writeAdmitted = true;
        _selectionChangedDuringWrite = false;
        Error = "";
        _lastPersistableSettings = settings.Clone();
        var needsDisplayContext = _displaySettings is null;
        if (needsDisplayContext) RebuildRows(settings);
        ClearWriteFeedback();
        var feedbackRevision = groupWrite ? GetSelectedSnapshot().Revision : _service.GetSnapshot().Revision;
        Exception? writeFailure = null;
        var writeCanceled = false;
        PublishAvailability();
        try
        {
            var writing = groupWrite && _service is IModbusRtuGroupMonitorService groups && groupId is not null
                ? groups.WriteGroupAsync(groupId, address, values, CancellationToken.None)
                : _service.WriteAsync(settings, address, values, CancellationToken.None);
            if (!groupWrite) _singleGroupId = groupId;
            if (needsDisplayContext) _displaySettings = settings;
            AcceptWriteFeedback(feedbackRevision);
            Refresh();
            await writing;
        }
        catch (OperationCanceledException) { writeCanceled = true; }
        catch (Exception ex) { writeFailure = ex; Error = ex.Message; RuntimeDiagnostics.RecordError("ModbusMonitor.Write", ex); }
        finally
        {
            Refresh();
            CompleteWriteFeedback(writeFailure, writeCanceled);
            // The captured in-flight request stays immutable. Once its readback
            // is reflected in the rows, align any newly selected row's editor.
            if (_selectionChangedDuringWrite)
            {
                _selectionChangedDuringWrite = false;
                SynchronizeSelectedRowEditor();
                ClearWriteFeedback();
            }
            _writeAdmitted = false;
            PublishAvailability();
        }
    }

    public void Refresh()
    {
        RefreshCommandState();
        RefreshPollingGroups();
        RefreshMonitoringDetails();
        var snapshot = GetSelectedSnapshot();
        RefreshWriteFeedback(snapshot);
        var ageSecond = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_displaySettings is not null && (_lastRevision != snapshot.Revision || _lastAgeSecond != ageSecond))
        {
            _lastAgeSecond = ageSecond;
            Statistics = UiText.Format("ModbusMonitorStatistics", "OK {0:N0} · Errors {1:N0} · Response {2}", snapshot.SuccessCount, snapshot.ErrorCount,
                snapshot.ResponseMilliseconds is { } ms ? ms.ToString("F1", CultureInfo.CurrentCulture) + " ms" : "—");
            if (snapshot.UpdatedAt is { } updated)
                Statistics += " · " + UiText.Format("ModbusMonitorLastAge", "Last response {0:N0} s ago", Math.Max(0, Math.Floor((DateTimeOffset.Now - updated).TotalSeconds)));
        }
        if (_displaySettings is not null && _lastRevision != snapshot.Revision)
        {
            _lastRevision = snapshot.Revision;
            Status = _stopRequested && IsBusy ? T("Stopping", "Stopping reading") : snapshot.State switch
            {
                ModbusMonitorState.Reading => T("Reading", "Reading"),
                ModbusMonitorState.Polling => T("Polling", "Reading automatically"),
                ModbusMonitorState.Stopped => snapshot.ValuesCurrent ? T("ReadComplete", "Read complete") : T("Stopped", "Stopped · last values shown"),
                ModbusMonitorState.Error => T("ErrorState", "Communication error"),
                ModbusMonitorState.Disconnected => T("Disconnected", "Disconnected"),
                _ => T("Ready", "Ready to read")
            };
            if (snapshot.WriteState != ModbusWriteState.None) Status += " · " + (snapshot.WriteState switch
            {
                ModbusWriteState.Queued => T("WriteQueued", "Write queued"),
                ModbusWriteState.Writing => T("Writing", "Writing"),
                ModbusWriteState.Verified => T("WriteVerified", "Write verified"),
                ModbusWriteState.NotVerified => T("WriteNotVerified", "Write not verified; inspect before retrying"),
                _ => T("WriteFailed", "Write failed; inspect before retrying")
            });
            if (!string.IsNullOrWhiteSpace(snapshot.Error)) Error = snapshot.Error;
            else if (_lastServiceError is not null && Error == _lastServiceError) Error = "";
            _lastServiceError = snapshot.Error;
            if (_displaySettings is { } settings)
                foreach (var row in Rows) row.UpdateReadState(snapshot.Values, settings, snapshot.ValuesCurrent, snapshot.UpdatedAt, snapshot.State);
        }
        var busy = IsBusy;
        if (_lastBusy != busy) { _lastBusy = busy; PublishAvailability(); }
        else RefreshAvailability();
    }

    private void RebuildRows(ModbusMonitorSettings settings)
    {
        // A repeat read rebuilds the table, but must not retarget a pending write.
        var width = settings.Function <= 2 || settings.ValueType is ModbusValueType.UInt16 or ModbusValueType.Int16 ? 1 : 2;
        Rows.Clear();
        SelectedRow = null;
        var definitions = settings.Items.OrderBy(item => item.Address).ToArray();
        var itemIndex = 0;
        for (var offset = 0; offset < settings.Quantity;)
        {
            var address = settings.Address + offset;
            if (itemIndex < definitions.Length && definitions[itemIndex].Address == address)
            {
                var item = definitions[itemIndex++];
                Rows.Add(new ModbusRegisterRow(address, offset, item.RegisterCount, item.RegisterCount, item));
                offset += item.RegisterCount;
            }
            else
            {
                var available = settings.Quantity - offset;
                if (itemIndex < definitions.Length) available = Math.Min(available, definitions[itemIndex].Address - address);
                var count = Math.Min(width, available);
                Rows.Add(new ModbusRegisterRow(address, offset, count, width));
                offset += count;
            }
        }
        OnPropertyChanged(nameof(EmptyVisibility));
    }
    private void PublishAvailability() { RefreshAvailability(); _stateChanged(); }
    public void RefreshAvailability()
    {
        foreach (var property in new[] { nameof(IsBusy), nameof(IsSettingsEnabled), nameof(IsTargetSettingsEnabled), nameof(IsWordSwapEnabled), nameof(BusyVisibility), nameof(IsWriteEditorEnabled), nameof(AvailabilityText), nameof(AvailabilityVisibility) }) OnPropertyChanged(property);
        NotifyMonitorSummary();
        OnPropertyChanged(nameof(IsGroupSelectionEnabled));
        StartCommand.NotifyCanExecuteChanged(); ReadOnceCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged();
        WriteCommand.NotifyCanExecuteChanged(); SaveSettingsCommand.NotifyCanExecuteChanged();
        NotifyCommandAvailability();
    }
    internal static bool TryNumber(string text, out int number)
    {
        var trimmed = text.Trim();
        return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(trimmed.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number) && number >= 0
            : int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 0;
    }
}

public sealed class ModbusRegisterRow(int address, int offset, int count, int width, ModbusItemDefinition? definition = null) : ViewModelBase
{
    private readonly ModbusItemDefinition? _definition = definition?.Clone();
    private string _raw = "—", _value = "—", _status = UiText.Get("ModbusMonitorNoValue", "Not read"), _updated = "—", _changed = "";
    public int Address { get; } = address;
    public string NameText => string.IsNullOrWhiteSpace(_definition?.Name) ? "—" : _definition.Name;
    public string EngineeringValueText { get; private set; } = "";
    public string AddressText => count == 1 ? Address.ToString(CultureInfo.InvariantCulture) : $"{Address}–{Address + count - 1}";
    public ushort[]? RawValues { get; private set; }
    public string RawText { get => _raw; private set => SetProperty(ref _raw, value); }
    public string ValueText { get => _value; private set => SetProperty(ref _value, value); }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public string UpdatedText { get => _updated; private set => SetProperty(ref _updated, value); }
    public string ChangeText { get => _changed; private set => SetProperty(ref _changed, value); }
    internal void Update(ushort[]? values, ModbusMonitorSettings settings, bool current, DateTimeOffset? updated) =>
        UpdateReadState(values, settings, current, updated, ModbusMonitorState.Idle);

    internal void UpdateReadState(ushort[]? values, ModbusMonitorSettings settings, bool current, DateTimeOffset? updated, ModbusMonitorState state)
    {
        if (values is null || offset + count > values.Length)
        {
            RawValues = null;
            RawText = ValueText = UpdatedText = "—";
            EngineeringValueText = ChangeText = "";
            StatusText = state switch
            {
                ModbusMonitorState.Reading or ModbusMonitorState.Polling => UiText.Get("ModbusMonitorReading", "Reading"),
                ModbusMonitorState.Error => UiText.Get("ModbusMonitorNoResponse", "No valid response"),
                ModbusMonitorState.Disconnected => UiText.Get("ModbusMonitorRowDisconnected", "Disconnected"),
                ModbusMonitorState.Stopped => UiText.Get("ModbusMonitorRowStopped", "Stopped"),
                _ => UiText.Get("ModbusMonitorNoValue", "Not read")
            };
            return;
        }
        var raw = values.AsSpan(offset, count).ToArray();
        ChangeText = RawValues is { } old && !old.AsSpan().SequenceEqual(raw) ? "●" : "";
        RawValues = raw;
        RawText = string.Join(" ", raw.Select(v => v.ToString("X4", CultureInfo.InvariantCulture)));
        UpdatedText = updated?.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture) ?? "—";
        StatusText = current ? UiText.Get("ModbusMonitorCurrent", "Current") : UiText.Get("ModbusMonitorStale", "Stale value");
        if (count < width) { EngineeringValueText = ""; ValueText = UiText.Get("ModbusMonitorUnpaired", "Missing 32-bit partner"); return; }
        if (_definition is { } item)
        {
            var interpreted = ModbusItemCodec.Decode(raw, item);
            EngineeringValueText = ModbusItemCodec.FormatEngineeringValue(raw, item);
            var text = double.IsFinite(interpreted.RawValue) && !double.IsFinite(interpreted.Value)
                ? UiText.Get("ModbusMonitorOverflow", "Scaling overflow") : EngineeringValueText;
            var label = item.ValueNames.FirstOrDefault(entry => entry.Value == interpreted.RawValue)?.Name;
            if (!string.IsNullOrWhiteSpace(label)) text = $"{label} ({text})";
            if (!string.IsNullOrWhiteSpace(item.Unit)) text += " " + item.Unit;
            if (item.BitFields is { } fields) text += " · " + ModbusObservedValues.FormatBits(fields, ModbusItemCodec.DecodeBits(raw, item));
            ValueText = text;
            return;
        }
        if (settings.Function <= 2) { EngineeringValueText = raw[0].ToString(CultureInfo.InvariantCulture); ValueText = raw[0] == 0 ? "0 · OFF" : "1 · ON"; return; }
        ushort Word(ushort value) => settings.SwapBytes ? (ushort)((value >> 8) | (value << 8)) : value;
        double decoded;
        if (width == 1) decoded = settings.ValueType == ModbusValueType.Int16 ? unchecked((short)Word(raw[0])) : Word(raw[0]);
        else
        {
            var first = Word(raw[0]); var second = Word(raw[1]);
            var bits = settings.SwapWords ? ((uint)second << 16) | first : ((uint)first << 16) | second;
            decoded = settings.ValueType switch { ModbusValueType.UInt32 => (double)bits, ModbusValueType.Int32 => (double)unchecked((int)bits), _ => (double)BitConverter.Int32BitsToSingle(unchecked((int)bits)) };
        }
        var result = decoded * settings.Scale;
        EngineeringValueText = result.ToString(settings.ValueType == ModbusValueType.Float32 && settings.Scale == 1 ? "G9" : "G17", CultureInfo.CurrentCulture);
        ValueText = double.IsFinite(decoded) && !double.IsFinite(result) ? UiText.Get("ModbusMonitorOverflow", "Scaling overflow") :
            result.ToString(settings.ValueType == ModbusValueType.Float32 && settings.Scale == 1 ? "G9" : "G17", CultureInfo.CurrentCulture);
    }
}

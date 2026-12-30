using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private RxCaptureService? _captures;
    private AutomationPipeHost? _automationHost;
    private AutomationController? _automationController;
    private readonly AutomationEventStatistics _automationEventStatistics = new();
    private Task? _automationStopTask;
    private readonly AutomationControlGate _automationControl = new();
    private int _activeGuiSends;
    private bool _isProfileSaveActive;
    private string? _automationLastResult;
    private string _automationStatus = UiText.Get("AutomationReady", "AI/CLI ready");

    public bool IsAutomationBusy => _automationControl.IsAutomationReserved;
    public bool IsBridgeStarting => _automationControl.IsBridgeStarting;
    public string AutomationStatusText => _automationStatus;
    public Infrastructure.AsyncRelayCommand CancelAutomationCommand { get; private set; } = null!;

    public PluginControlViewModel PluginControl { get; private set; } = null!;

    internal void RefreshPluginControl() => PluginControl.Refresh(
        _automationHost?.IsListening == true, IsAutomationBusy,
        _automationSequenceRunId is null ? null : $"시퀀스 진행 중 · {CompletedSequenceSteps}/{_runningSequenceTotalSteps} 단계 완료");

    internal void StartAutomation(WindowAutomationPolicy policy)
    {
        void CancelActive()
        {
            if (policy.Permissions.Scope != AutomationScope.Full) TabGroup?.PendingLibraryWrite?.Cancel();
            _automationController?.CancelActiveSequence();
            _captures?.Cancel();
        }

        PluginControl = new(policy, CancelActive);
        CancelAutomationCommand = new Infrastructure.AsyncRelayCommand(() =>
        {
            CancelActive();
            return Task.CompletedTask;
        }, () => IsAutomationBusy);
        try
        {
            var instanceId = PluginControl.InstanceId;
            var storage = RuntimeInstanceStorage.Current;
            _captures = new RxCaptureService(Path.Combine(storage.AutomationRoot, "captures", instanceId));
            SynchronousRx += OnCaptureBytes;
            _serialService.StatusChanged += OnCaptureConnectionChanged;
            var controller = _automationController = new AutomationController(new AutomationDeviceAdapter(this), _captures, PluginControl.Access,
                new DeviceReservations(Path.Combine(storage.AutomationRoot, "reservations"), instanceId));
            _automationHost = new AutomationPipeHost(instanceId, async (request, token) =>
            {
                await PluginControl.Loaded.WaitAsync(token).ConfigureAwait(false);
                return await controller.HandleAsync(request, token).ConfigureAwait(false);
            }, ex =>
            {
                RuntimeDiagnostics.RecordError("AutomationPipeHost", ex);
                RunOnUiThread(() => SetAutomationStatus("AI/CLI error: " + ex.Message));
            }, storage.AutomationInstancesDirectory, supportsTabStatus: true);
            _automationHost.Start();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Automation.Start", ex);
            SetAutomationStatus("AI/CLI unavailable: " + ex.Message);
        }
    }

    private Task StopAutomationAsync(CancellationToken cancellationToken = default)
    {
        if (_automationStopTask is null)
        {
            _automationStopTask = StopAutomationCoreAsync();
            // A timed-out caller may already have closed the window when cleanup
            // eventually fails. Observe and report that late exception as well.
            _ = _automationStopTask.ContinueWith(task =>
                RuntimeDiagnostics.RecordError("Automation.Stop", task.Exception!), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return _automationStopTask.WaitAsync(cancellationToken);
    }

    private async Task StopAutomationCoreAsync()
    {
        _automationController?.CancelActiveSequence();
        _captures?.Cancel();
        if (_automationHost is { } host)
        {
            try { await host.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Automation.Host.Stop", ex); }
            finally { _automationHost = null; }
        }
        if (_automationController is { } controller)
        {
            _automationController = null;
            try { await controller.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Automation.Controller.Stop", ex); }
        }
        SynchronousRx -= OnCaptureBytes;
        _serialService.StatusChanged -= OnCaptureConnectionChanged;
        if (_captures is { } captures)
        {
            _captures = null;
            await captures.DisposeAsync().ConfigureAwait(false);
        }
        if (PluginControl is { } control) await control.PendingSave.ConfigureAwait(false);
    }

    private void OnCaptureBytes(long generation, ReceivedByteChunk chunk)
    {
        var captures = _captures;
        if (captures?.SnapshotActiveAcceptedBytes() >= 0)
            captures.Offer(generation, chunk.Bytes, chunk.ReceivedTimestamp);
    }

    private CaptureConnection CaptureConnectionSnapshot
    {
        get
        {
            // A reconnect can occur between separate state reads. Never combine
            // the old session's disconnected flag with the new generation.
            while (true)
            {
                var generation = _serialService.ReceiveSessionGeneration;
                var connected = _serialService.IsConnected;
                var errors = SerialErrorAccumulator.IntegrityErrors(_serialService);
                if (generation == _serialService.ReceiveSessionGeneration) return new(connected, generation, errors);
            }
        }
    }

    private void OnCaptureConnectionChanged(object? sender, EventArgs args) =>
        _captures?.RefreshConnection(() => CaptureConnectionSnapshot);

    internal AutomationDeviceState AutomationState()
    {
        var settings = _serialService.IsConnected
            ? _lastSuccessfulSerialSettings ?? _currentSerialSettings
            : _currentSerialSettings;
        var effectiveBaudRate = _serialService.IsConnected && _serialService.AppliedBaudRate > 0
            ? _serialService.AppliedBaudRate : settings.BaudRate;
        var busyReason = IsModbusBusy ? "modbus" : IsSequenceRunning ? "sequence" :
            IsBridgeStarting ? "bridge_starting" : IsBridgeActive ? "bridge" :
            IsAutoReconnectRunning ? "reconnect" : IsAutomationBusy ? "automation" :
            IsTerminalDirectInputEnabled ? "direct_input" : _activeGuiSends > 0 ? "manual_tx" :
            _isProfileSaveActive ? "profile_save" : _serialConfigurationBusy ? "configuration" :
            _serialControlLineBusy ? "control_line" : IsBusy ? "gui" : null;
        return new(_serialService.IsConnected, settings.PortName, effectiveBaudRate,
            _serialService.ReceiveSessionGeneration, _currentSerialSettings.Encoding.ToString(),
            CaptureConnectionSnapshot.SerialErrorCount, busyReason is not null, _serialService.LastError,
            settings.DataBits, settings.Parity.ToString(), settings.StopBits.ToString(), settings.Handshake.ToString(),
            SelectedRxDisplayMode == RxDisplayMode.Hex ? "hex" : "terminal", HexGroupTimeoutMs, busyReason,
            typeof(MainViewModel).Assembly.GetName().Version?.ToString(3), AutomationContract.Version, AutomationContract.Features,
            InstanceId: PluginControl?.InstanceId, TabName: SerialTab?.Alias, TabNumber: TabGroup?.Tabs.IndexOf(this) + 1,
            IsActiveTab: TabGroup is null ? null : TabGroup.Active == this);
    }

    private void SetAutomationStatus(string text)
    {
        RefreshSerialControlLineProperties();
        _automationStatus = text;
        OnPropertyChanged(nameof(AutomationStatusText));
        OnPropertyChanged(nameof(IsAutomationBusy));
        OnPropertyChanged(nameof(CanSendManualTx));
        OnPropertyChanged(nameof(CanStartBridge));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanToggleConnection));
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        OnPropertyChanged(nameof(CanChangeTerminalMode));
        OnPropertyChanged(nameof(CanEditCommandSequences));
        OnPropertyChanged(nameof(CanEditSelectedCommandSequence));
        OnPropertyChanged(nameof(CanEditSelectedCommandSequenceStep));
        ConnectCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged();
        SendSavedCommandCommand.NotifyCanExecuteChanged();
        RunCommandSequenceCommand.NotifyCanExecuteChanged();
        StartBridgeCommand.NotifyCanExecuteChanged();
        SaveProfileCommand.NotifyCanExecuteChanged();
        LoadProfileCommand.NotifyCanExecuteChanged();
        ResetProfileCommand.NotifyCanExecuteChanged();
        CancelAutomationCommand.NotifyCanExecuteChanged();
        RefreshModbusAvailability();
    }

    private async Task<object> ReadAutomationEventStatsAsync(JsonElement args, CancellationToken token)
    {
        var status = new AutomationEventStatistics.Status(JsonNamingPolicy.CamelCase.ConvertName(CurrentEventCollectionState.ToString()),
            SelectedRxDisplayMode == RxDisplayMode.Hex ? "hex" : "terminal", _eventDetector.PendingInputLineCount,
            _eventDetector.DroppedInputLineCount, _eventDetector.RuleEvaluationErrorCount);
        var statistics = _eventDetector.Statistics;
        var page = await Task.Run(() => _automationEventStatistics.Read(statistics, status, args, DateTimeOffset.UtcNow, token), token);
        PluginControl.Access.Demand("event_stats");
        return page;
    }

    private async Task<object> InvokeAutomationOnUiAsync(string operation, JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cleanup = operation is "release" or "capture_result" or "sequence_progress";
        if (Volatile.Read(ref _shutdownStarted) != 0 && !cleanup)
            throw new AutomationException("shutting_down", "The GUI is shutting down.");
        if (!cleanup) await InitializeAsync().WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _shutdownStarted) != 0 && !cleanup)
            throw new AutomationException("shutting_down", "The GUI is shutting down.");
        // Recheck after dispatcher waits, including each background sequence TX.
        if (!cleanup && operation is not ("reserve" or "validate_send"))
            PluginControl?.Access.Demand(operation);
        if (AutomationArguments.SupportsConnectionScope(operation) && args.TryGetProperty("sessionGeneration", out _) &&
            args.TryGetProperty("port", out _))
            VerifyLibraryConnection(args);
        switch (operation)
        {
            case "status": return AutomationState();
            case "get_control_lines":
                return ReadAutomationControlLines(args);
            case "set_control_line":
                return await ChangeAutomationControlLineAsync(args, cancellationToken);
            case "rule_list":
            case "rule_apply":
                return await InvokeRuleAutomationOnUiAsync(operation, args, cancellationToken);
            case "sequence_list":
            case "sequence_get":
            case "sequence_save":
            case "sequence_delete":
            case "sequence_progress":
                return await InvokeSequenceAutomationOnUiAsync(operation, args, cancellationToken);
            case "ports":
                var ports = await _serialService.GetAvailablePortsAsync(cancellationToken);
                return new { ports };
            case "list_commands":
            case "command_apply":
            case "command_run":
                return await InvokeQuickAutomationOnUiAsync(operation, args, cancellationToken);
            case "event_stats":
                return await ReadAutomationEventStatsAsync(args, cancellationToken);
            case "reserve":
                var keepDirectInput = args.String("operation") is "set_control_line" or "configure" or "rule_apply" or "command_apply";
                var busy = keepDirectInput
                    ? IsBusy || IsModbusBusy || IsSequenceRunning || IsBridgeActive || IsBridgeStarting || IsAutoReconnectRunning ||
                        IsAutomationBusy || _activeGuiSends > 0 || _isProfileSaveActive || _serialConfigurationBusy || _serialControlLineBusy
                    : AutomationState().Busy;
                if (busy || !_automationControl.TryReserveAutomation())
                    throw new AutomationException("busy", "GUI TX, sequence, bridge, reconnect, connection change or another AI/CLI operation is active.");
                _automationSerialControl = keepDirectInput;
                _automationLastResult = null;
                SetAutomationStatus(UiText.Get("AutomationActive", "AI/CLI active — RX capture / control"));
                return AutomationState();
            case "release":
                try
                {
                    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("sequenceProgress", out var finalProgress))
                        ApplyAutomationSequenceProgress(finalProgress);
                }
                finally
                {
                    _automationControl.ReleaseAutomation();
                    _automationSerialControl = false;
                    SetAutomationStatus(_automationLastResult ?? UiText.Get("AutomationReady", "AI/CLI ready"));
                }
                return AutomationState();
            case "capture_result":
                var captureStatus = args.String("captureStatus") ?? "unknown";
                _automationLastResult = $"AI/CLI {captureStatus}: {args.GetProperty("storedBytes").GetInt64():N0} B";
                if (args.String("error") is { } captureError)
                {
                    SetStatus("AI/CLI: " + captureError);
                    RuntimeDiagnostics.RecordError("Automation.Capture", new IOException(captureError));
                }
                return new { recorded = true };
            case "connect":
            {
                AutomationArguments.CheckSession(args, _serialService.ReceiveSessionGeneration);
                var port = args.String("port") ?? throw new AutomationException("invalid_argument", "port is required.");
                var baud = args.Integer("baudRate", 115200);
                if (baud is < AutomationSerialConfiguration.MinBaudRate or > AutomationSerialConfiguration.MaxBaudRate)
                    throw new AutomationException("invalid_argument", "baudRate must be an integer between 1 and 10,000,000.");
                return await AutomationConnectionOperation.ConnectAsync(port, baud, AutomationState, RefreshPortsAsync,
                    () =>
                    {
                        AutomationArguments.CheckSession(args, _serialService.ReceiveSessionGeneration);
                        if (!IsMockPortName(port) && TabGroup?.PortOwner(this, port) is { } owner)
                            throw new AutomationException("port_in_use",
                                $"{port} is reserved by another tab ({owner.PluginControl.InstanceId}). Check its status before connecting.");
                        var displayPort = PortNames.FirstOrDefault(p => string.Equals(GetActualPortName(p), port, StringComparison.OrdinalIgnoreCase));
                        if (displayPort is null) throw new AutomationException("port_not_found", "Port is not available in this GUI instance.");
                        SelectedPort = displayPort;
                        SelectedBaudRate = baud;
                    }, token => ConnectAsync(token, isAutomation: true), cancellationToken);
            }
            case "disconnect":
                await DisconnectAsync(cancellationToken);
                return AutomationState();
            case "configure":
                return await ConfigureAutomationSerialAsync(args, cancellationToken);
            case "set_mode":
            {
                if (!IsAutomationBusy) throw new AutomationException("busy", "No control reservation.");
                var requestedMode = args.String("mode");
                if (requestedMode is not ("terminal" or "hex"))
                    throw new AutomationException("invalid_argument", "mode must be terminal or hex. Changing mode clears visible logs and changes GUI manual TX interpretation.");
                cancellationToken.ThrowIfCancellationRequested();
                SelectedRxDisplayMode = requestedMode == "hex" ? RxDisplayMode.Hex : RxDisplayMode.Terminal;
                return AutomationState();
            }
            case "validate_send":
                if (IsTxHeld) throw new AutomationException("tx_paused", TxHoldText);
                var requestedText = args.String("command") ?? throw new AutomationException("invalid_argument", "command is required.");
                if (args.String("txMode", "text") == "hex" && !HexPayloadParser.TryParse(requestedText, out _, out var hexError))
                    throw new AutomationException("invalid_argument", hexError);
                return new { valid = true };
            case "send":
            {
                if (!IsAutomationBusy) throw new AutomationException("busy", "No control reservation.");
                AutomationSendContext.Verify(args, CaptureConnectionSnapshot);
                if (IsTxHeld) throw new AutomationException("tx_paused", TxHoldText);
                var command = args.String("command") ?? throw new AutomationException("invalid_argument", "command is required.");
                SetAutomationStatus("AI/CLI RX: " + (command.Length > 40 ? command[..40] + "…" : command));
                if (!Enum.TryParse<TxLineEndingMode>(args.String("lineEnding", "crlf"), true, out var ending))
                    throw new AutomationException("invalid_argument", "Invalid lineEnding.");
                var mode = args.String("txMode", "text") == "hex" ? TxSendMode.Hex : TxSendMode.Terminal;
                var sent = await SendCommandAsync(new TxCommand("AI/CLI", command) { LineEndingMode = ending },
                    addToHistory: true, modeOverride: mode, cancellationToken: cancellationToken, isAutomation: true);
                if (!sent) throw new AutomationException("send_error", "TX failed. Inspect GUI health/status. Do not automatically retry.");
                return new { sent = true };
            }
            default: throw new AutomationException("unknown_operation", "Unsupported GUI operation.");
        }
    }

    private sealed class AutomationDeviceAdapter(MainViewModel owner) : IAutomationDevice
    {
        public CaptureConnection Connection => owner.CaptureConnectionSnapshot;

        public Task<object> InvokeAsync(string operation, JsonElement args, CancellationToken cancellationToken)
            => AutomationDispatch.InvokeAsync(owner._dispatcherQueue.HasThreadAccess,
                callback => owner._dispatcherQueue.TryEnqueue(() => callback()),
                () => owner.InvokeAutomationOnUiAsync(operation, args, cancellationToken), cancellationToken);
    }
}

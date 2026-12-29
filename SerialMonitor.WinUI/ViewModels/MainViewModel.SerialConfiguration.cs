using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private Task<T> RunOrderedSerialChangeAsync<T>(Func<CancellationToken, Task<T>> change, CancellationToken token) =>
        _terminalInputSession is { } input ? input.RunOrderedAsync(change, token) : change(token);
    private event Action<long, ReceivedByteChunk> SynchronousRx
    {
        add
        {
            if (_serialService is SerialService native) native.BorrowedBytesReceived += value;
            else _serialService.CaptureBytesReceived += value;
        }
        remove
        {
            if (_serialService is SerialService native) native.BorrowedBytesReceived -= value;
            else _serialService.CaptureBytesReceived -= value;
        }
    }

    private bool _serialConfigurationBusy;
    private bool _automationSerialControl;

    public bool CanEditSerialParameters => !IsShuttingDown && !IsBusy && !IsModbusBusy && !IsAutoReconnectRunning &&
        !IsAutomationBusy && !_serialControlLineBusy && !_serialConfigurationBusy && !IsSequenceRunning &&
        !_isProfileSaveActive && !IsBridgeStarting && !IsBridgeActive;

    internal SerialPortConfiguration SerialConfiguration => IsConnected && _serialService.AppliedConfiguration is { } live
        ? live : SerialPortConfiguration.FromSettings(_currentSerialSettings);

    internal Task<bool> ApplyTabConfigurationAsync(SerialPortConfiguration requested)
    {
        if (SerialConfiguration == requested) return Task.FromResult(true);
        if (!CanEditSerialParameters) return Task.FromResult(false);
        // One ordered driver update avoids partial framing changes while the port is open.
        if (IsConnected) return ChangeSerialConfigurationFromGuiAsync(requested);
        SelectedBaudRate = requested.BaudRate;
        SelectedDataBits = requested.DataBits;
        SelectedParity = requested.Parity;
        SelectedStopBits = requested.StopBits;
        SelectedHandshake = requested.Handshake;
        return Task.FromResult(true);
    }

    private bool RequestLiveSerialParameter(Func<SerialPortConfiguration, SerialPortConfiguration> change)
    {
        if (!IsConnected) return false;
        if (CanEditSerialParameters)
            _ = ChangeSerialConfigurationFromGuiAsync(change(SerialConfiguration));
        else RefreshSerialParameterProperties();
        return true;
    }

    private async Task<bool> ChangeSerialConfigurationFromGuiAsync(SerialPortConfiguration requested)
    {
        var generation = _serialService.ReceiveSessionGeneration;
        var token = _connectionCancellation?.Token ?? CancellationToken.None;
        _serialConfigurationBusy = true;
        _activeGuiSends++;
        NotifyCommandStates();
        try
        {
            var applied = await RunOrderedSerialChangeAsync(ct => _serialService.ConfigureAsync(requested, generation, ct), token);
            if (!IsConnected || _serialService.ReceiveSessionGeneration != generation) return false;
            ApplyConfirmedSerialConfiguration(applied);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
            Infrastructure.RuntimeDiagnostics.RecordError("SerialConfiguration.Change", ex);
            return false;
        }
        finally
        {
            _activeGuiSends--;
            _serialConfigurationBusy = false;
            RefreshSerialParameterProperties();
            NotifyCommandStates();
        }
    }

    private void ApplyConfirmedSerialConfiguration(SerialPortConfiguration applied)
    {
        applied.ApplyTo(_currentSerialSettings);
        if (_lastSuccessfulSerialSettings is { } previous) applied.ApplyTo(previous);
        _selectedBaudRate = applied.BaudRate;
        _lastSuccessfulBaudRate = applied.BaudRate;
        if (!BaudRates.Contains(applied.BaudRate)) BaudRates.Add(applied.BaudRate);
        RefreshAutomaticHexGroupTimeoutDefault();
        RefreshSerialParameterProperties();
        NotifyConnectionSelectionCommandState();
        var summary = $"{applied.BaudRate} bps, {applied.DataBits} data bits, {applied.Parity}, {applied.StopBits} stop bits, {applied.Handshake}";
        RecordSettingsChange("Serial port", SettingsApplyBehavior.Immediate, summary);
        FanOutLogLine(LogLine.System("Serial configuration: " + summary), fileEligible: true, detectEvent: false);
        RestartSerialBusUtilizationMeasurement("serial configuration changed");
        SetStatus("Serial configuration applied: " + summary);
    }

    private void RefreshSerialParameterProperties()
    {
        foreach (var name in new[] { nameof(CanEditSerialParameters), nameof(SelectedBaudRate), nameof(SelectedDataBits),
            nameof(SelectedParity), nameof(SelectedStopBits), nameof(SelectedHandshake), nameof(ConnectionStateText),
            nameof(CompactConnectionStatusText), nameof(HexGroupTimeoutRecommendationText) }) OnPropertyChanged(name);
        RefreshSerialControlLineProperties();
    }
}

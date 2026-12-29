using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _log = Button("", "SshLog");
    private readonly Button _logFolder = IconButton("SshOpenLogFolder", "Open SSH log folder", "\uE838");
    private volatile SshOutputLog? _outputLog;
    private SshLogForm? _logSetup;
    private Task _logClosed = Task.CompletedTask;
    private bool _startingLog, _stoppingLog;
    private string? _lastLogPath, _logError;

    // Runs on the SSH worker, including when this tab is in the background.
    private Task ReceiveOutputAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        _outputLog?.TryWrite(bytes);
        return _terminal.RenderAsync(bytes, token);
    }

    private void UpdateLogButtons()
    {
        if (_closed || _session is null)
        {
            _logSetup?.Close();
            _logSetup = null;
        }
        if (_closed) return;
        var recording = _outputLog is not null;
        var label = _stoppingLog ? UiText.Get("TabLogStopping", "Stopping") :
            recording ? UiText.Get("StopLogSaving", "Stop Logging") : UiText.Get("StartLogSaving", "Start Logging");
        SshTool.Set(_log, recording ? SshTool.Stop : SshTool.Record, label,
            _stoppingLog ? "Stop…" : recording ? "Stop" : "Log", active: recording);
        _log.IsEnabled = !_startingLog && !_stoppingLog && _connection is { IsCancellationRequested: false } &&
            (recording || _session is not null);
        _logFolder.Visibility = _lastLogPath is null ? Visibility.Collapsed : Visibility.Visible;
        if (_lastLogPath is not null)
            AppToolTipService.SetToolTip(_logFolder, UiText.Get("SshOpenLogFolder", "Open SSH log folder") + "\n" + _lastLogPath);
    }

    private async Task ToggleLogAsync()
    {
        if (_closed || _startingLog || _stoppingLog) return;
        if (_outputLog is not null)
        {
            await StopLogAsync();
            return;
        }
        if (_session is not { } session || !CanSendInput(session)) return;
        try
        {
            var initial = _lastLogPath is null ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify),
                "SerialMonitor", "SSH") : Path.GetDirectoryName(_lastLogPath)!;
            var setup = new SshLogForm(_host, session.Profile, initial, path => StartLogAsync(session, path));
            _logSetup = setup;
            setup.Closed += () => { if (_logSetup == setup) _logSetup = null; };
            setup.Show(_log);
        }
        catch (Exception ex) { ReportLogError(ex); }
    }

    private async Task StartLogAsync(SshSession session, string directory)
    {
        if (!CanSendInput(session) || _outputLog is not null || _startingLog) return;
        var token = _connection!.Token;
        _startingLog = true;
        try
        {
            var log = await SshOutputLog.StartAsync(directory, session.Profile, token);
            if (_session != session || token.IsCancellationRequested || _closed)
            {
                await log.DisposeAsync();
                return;
            }
            _lastLogPath = log.FilePath;
            _outputLog = log;
            _logClosed = ObserveLogAsync(log);
            if (_logError is not null)
            {
                _logError = null;
                Update();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _startingLog = false;
            UpdateLogButtons();
        }
    }

    private Task StopLogAsync()
    {
        if (_outputLog is { } log && !_stoppingLog)
        {
            _stoppingLog = true;
            UpdateLogButtons();
            log.Stop();
        }
        return _logClosed;
    }

    private async Task ObserveLogAsync(SshOutputLog log)
    {
        try { await log.Completion; }
        catch (Exception ex) { ReportLogError(ex); }
        finally
        {
            _outputLog = null;
            _stoppingLog = false;
            UpdateLogButtons();
        }
    }

    private void ReportLogError(Exception error)
    {
        RuntimeDiagnostics.RecordError("SSH.Log", error);
        _logError = UiText.Format("SshLogError", "SSH log error · {0}", error.Message);
        if (!_closed) ReportError(_logError);
    }

    private async Task OpenLogFolderAsync()
    {
        if (_lastLogPath is not { } path) return;
        try
        {
            if (!await Windows.System.Launcher.LaunchFolderPathAsync(Path.GetDirectoryName(path)!))
                ReportError(UiText.Get("SshLogFolderFailed", "Could not open the SSH log folder."));
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }
}

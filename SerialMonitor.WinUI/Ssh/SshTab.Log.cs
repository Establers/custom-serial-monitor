using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab
{
    private readonly Button _log = Button("", "SshLog");
    private readonly Button _logFolder = IconButton("SshOpenLogFolder", "Open SSH log folder", "\uE838");
    private volatile SshOutputLog? _outputLog;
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
        if (_closed) return;
        var recording = _outputLog is not null;
        _log.Content = _stoppingLog ? UiText.Get("TabLogStopping", "Stopping") :
            recording ? UiText.Get("StopLogSaving", "Stop Logging") : UiText.Get("StartLogSaving", "Start Logging");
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
        var token = _connection!.Token;
        _startingLog = true;
        UpdateLogButtons();
        try
        {
            var directory = await ChooseLogDirectoryAsync(session.Profile);
            if (directory is null || !CanSendInput(session)) return;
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
        catch (Exception ex) { if (_session == session) ReportLogError(ex); }
        finally
        {
            _startingLog = false;
            UpdateLogButtons();
        }
    }

    private async Task<string?> ChooseLogDirectoryAsync(SshProfile profile)
    {
        var initial = _lastLogPath is null ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify),
            "SerialMonitor", "SSH") : Path.GetDirectoryName(_lastLogPath)!;
        var path = Input("SshLogDirectory", initial, 4096);
        var label = UiText.Get("SshLogDirectory", "Save folder");
        AutomationProperties.SetName(path, label);
        var browse = Button(UiText.Get("SshBrowse", "Browse"), "SshLogBrowse");
        var hint = new TextBlock
        {
            FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap,
            Text = UiText.Get("SshLogHint", "Only new output is saved. Echoed commands and sensitive data may be included.")
        };
        var form = new StackPanel { Width = 376, Spacing = 6 };
        form.Children.Add(new TextBlock { Text = profile.DisplayAddress(), TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        form.Children.Add(WithActions(path, browse));
        form.Children.Add(hint);
        var dialog = Dialog(this, UiText.Get("SshLogTitle", "SSH output log"), Scroll(this, form),
            UiText.Get("StartLogSaving", "Start Logging"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        void Validate() => dialog.IsPrimaryButtonEnabled = browse.IsEnabled && Path.IsPathFullyQualified(path.Text.Trim());
        path.TextChanged += (_, _) => Validate();
        browse.Click += async (_, _) =>
        {
            browse.IsEnabled = false;
            Validate();
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_host));
                if (await picker.PickSingleFolderAsync() is { } folder) path.Text = folder.Path;
            }
            catch (Exception ex) { hint.Text = ex.Message; }
            finally { browse.IsEnabled = true; Validate(); }
        };
        Validate();
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? path.Text.Trim() : null;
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

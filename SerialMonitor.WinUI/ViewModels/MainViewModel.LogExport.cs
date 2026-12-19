using System.ComponentModel;
using Microsoft.UI.Dispatching;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ILogHistoryExporter _logHistoryExporter;
    private readonly CancellationTokenSource _logHistoryExportCancellation = new();
    private Task? _logHistoryExportTask;
    private DispatcherQueueTimer? _logHistoryExportProgressTimer;
    private bool _isLogHistoryExporting;
    private bool _lastCanExportLogHistory;

    public LogHistoryExportViewModel LogHistoryExport { get; } = new();

    public bool CanExportLogHistory => !_isLogHistoryExporting && Log.TotalRetainedLineCount > 0 &&
        Volatile.Read(ref _shutdownStarted) == 0 && !_logHistoryExportCancellation.IsCancellationRequested;

    public async Task ExportLogHistoryAsync(Func<string, Task<string?>> selectPath)
    {
        if (!CanExportLogHistory) return;

        _isLogHistoryExporting = true;
        NotifyExportAvailability();
        var cancellationToken = _logHistoryExportCancellation.Token;
        try
        {
            // Freeze the UI-owned history synchronously at the button click, before
            // opening the picker or yielding to reception/retention updates.
            var capturedAt = DateTimeOffset.Now;
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Log.GetRetainedLinesSnapshot();
            if (snapshot.Count == 0)
            {
                RecordLogFileActionError(UiText.Get("LogHistoryEmpty", "No current logs to export."));
                return;
            }

            // A new selection after disconnect does not change the source of retained records.
            var suggestedName = LogHistoryExportFileName.Create(snapshot[0].Timestamp, capturedAt,
                SerialTab?.Alias, _lastSuccessfulSerialSettings?.PortName ?? TabPort);
            var path = await selectPath(suggestedName);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) return;

            if (LogDestinationConflict(path) is { } conflict)
            {
                RecordLogFileActionError(conflict);
                return;
            }

            _exportingLogPath = path;
            cancellationToken = LogHistoryExport.Begin(cancellationToken);
            RecordLogFileActionSuccess(UiText.Format("LogHistorySaving", "Exporting {0:N0} log records...", snapshot.Count));
            if (_logHistoryExportProgressTimer is null)
            {
                _logHistoryExportProgressTimer = _dispatcherQueue.CreateTimer();
                _logHistoryExportProgressTimer.Interval = TimeSpan.FromMilliseconds(100);
                _logHistoryExportProgressTimer.Tick += OnLogHistoryExportProgressTick;
            }
            _logHistoryExportProgressTimer.Start();
            _logHistoryExportTask = _logHistoryExporter.ExportAsync(path, snapshot, cancellationToken, LogHistoryExport);
            await _logHistoryExportTask;
            // Successful return means the file has already been committed. A late
            // Cancel must not claim that an existing file was preserved at this point.
            RecordLogFileActionSuccess(UiText.Format("LogHistorySaved", "Exported {0:N0} log records: {1}", snapshot.Count, path));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!_logHistoryExportCancellation.IsCancellationRequested)
                RecordLogFileActionSuccess(UiText.Get("LogHistoryCanceled", "Log export was canceled."));
        }
        catch (Exception ex)
        {
            RecordLogFileActionError(UiText.Format("LogHistorySaveFailed", "Log export failed: {0}", ex.Message));
        }
        finally
        {
            _logHistoryExportProgressTimer?.Stop();
            LogHistoryExport.Finish();
            _logHistoryExportTask = null;
            _exportingLogPath = null;
            _isLogHistoryExporting = false;
            NotifyExportAvailability();
        }
    }

    private void OnLogHistoryExportProgressTick(DispatcherQueueTimer sender, object args) =>
        LogHistoryExport.RefreshProgress();

    private void OnLogHistoryPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(LogViewModel.LastRuleEvaluationError) && Log.LastRuleEvaluationError is { } ruleError)
            RecordRuleEditError(ruleError);
        if (args.PropertyName == nameof(LogViewModel.TotalRetainedLineCount))
            NotifyExportAvailability();
    }

    private void NotifyExportAvailability()
    {
        var available = CanExportLogHistory;
        if (_lastCanExportLogHistory == available) return;
        _lastCanExportLogHistory = available;
        OnPropertyChanged(nameof(CanExportLogHistory));
        OnPropertyChanged(nameof(FileLoggingToolbarToolTip));
    }

    private void CancelLogHistoryExport()
    {
        _logHistoryExportCancellation.Cancel();
        NotifyExportAvailability();
    }
}

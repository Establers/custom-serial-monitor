using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly LogDirectoryValidator _logDirectoryValidator = new();
    private readonly CancellationTokenSource _settingsValidationCancellation = new();
    private readonly HashSet<string> _pendingLogStartSettings = new(StringComparer.Ordinal);
    private bool _isLogSaveDirectoryValidating;
    private string? _rejectedLogDirectory;
    private long _logDestinationVersion;
    private LogPathReservation? _logReservation;
    private string? _exportingLogPath;

    private void ReleaseLogReservation()
    {
        _logReservation?.Dispose();
        _logReservation = null;
    }

    // The tabs share a dispatcher. Check and claim before yielding for the
    // filesystem probe, including when the device is not connected yet.
    private string? LogDestinationConflict(string path)
    {
        var destination = Path.GetFullPath(path);
        bool Matches(string? candidate) => !string.IsNullOrWhiteSpace(candidate) &&
            string.Equals(destination, Path.GetFullPath(candidate), StringComparison.OrdinalIgnoreCase);
        bool UsesPath(MainViewModel tab) =>
            Matches(tab._logReservation?.FullPath) || Matches(tab._exportingLogPath) ||
            Matches(tab._fileLogWriter.CurrentLogFilePath);

        var owner = TabGroup is null ? (UsesPath(this) ? this : null) : TabGroup.Tabs.FirstOrDefault(UsesPath);
        return owner is null ? null : UiText.Format("LogDestinationReserved",
            "The file is in use or reserved by {0}. Choose a different file name.", owner.TabLabel);
    }

    public bool CanEditLogSaveDirectory => CanEditLogFileName && !_isLogSaveDirectoryValidating;

    // Only a validated directory belongs in profiles, other tabs and file writer requests.
    public string LogDirectoryInput
    {
        get => _rejectedLogDirectory ?? LogSaveDirectory;
        set => _ = SetLogSaveDirectoryAsync(value);
    }

    public string LogDirectoryError => _rejectedLogDirectory is null ? string.Empty :
        UiText.Get("InvalidLogDirectory", "Can't save here. Check the path and write permissions.");

    public string LogDirectoryErrorDetail { get; private set; } = string.Empty;

    public string LogFolderSummary => _isLogSaveDirectoryValidating
        ? UiText.Get("CheckingLogDirectory", "Checking folder…") : LogSaveDirectory;

    // Keep the last directory visible when two ports share a long path prefix.
    private int FolderSplit => Math.Max(0, Path.TrimEndingDirectorySeparator(LogFolderSummary)
        .LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]));
    public string LogFolderPrefix => LogFolderSummary[..FolderSplit];
    public string LogFolderSuffix => LogFolderSummary[FolderSplit..];

    internal bool CanStartFileLogging => !IsShuttingDown && !_isLogSaveDirectoryValidating && _rejectedLogDirectory is null;

    public int PendingLogStartSettingsCount => _pendingLogStartSettings.Count;

    public async Task<bool> SetLogSaveDirectoryAsync(string? directory)
    {
        if (IsShuttingDown || _settingsValidationCancellation.IsCancellationRequested) return false;
        if (!CanEditLogSaveDirectory)
        {
            OnPropertyChanged(nameof(LogSaveDirectory));
            OnPropertyChanged(nameof(LogDirectoryInput));
            return false;
        }

        var normalized = directory?.Trim() ?? string.Empty;
        if (_rejectedLogDirectory is null && string.Equals(LogSaveDirectory, normalized, StringComparison.Ordinal))
        {
            return true;
        }

        var version = _logDestinationVersion;
        var cancellationToken = _settingsValidationCancellation.Token;
        _isLogSaveDirectoryValidating = true;
        NotifyLogDirectoryValidationState();
        try
        {
            var result = await _logDirectoryValidator.ValidateAsync(normalized, cancellationToken);
            // A temporarily busy tab still owns the pending edit. Dropping its result
            // would re-enable recording to the previous directory after a failed check.
            if (cancellationToken.IsCancellationRequested || version != _logDestinationVersion || IsShuttingDown)
            {
                return false;
            }

            if (!result.IsValid)
            {
                _rejectedLogDirectory = normalized;
                LogDirectoryErrorDetail = result.Error;
                RecordSettingsValidationError(LogDirectoryError);
                return false;
            }

            _rejectedLogDirectory = null;
            LogDirectoryErrorDetail = string.Empty;
            _currentLogSettings.SaveDirectory = result.Directory;
            _currentSerialSettings.SaveDirectory = result.Directory;
            RecordSettingsChange("Log save directory", SettingsApplyBehavior.NextLogStart, result.Directory);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (version != _logDestinationVersion || cancellationToken.IsCancellationRequested || IsShuttingDown) return false;
            _rejectedLogDirectory = normalized;
            LogDirectoryErrorDetail = ex.Message;
            RuntimeDiagnostics.RecordError("LogFolder.Validation", ex);
            RecordSettingsValidationError(LogDirectoryError);
            return false;
        }
        finally
        {
            _isLogSaveDirectoryValidating = false;
            if (!cancellationToken.IsCancellationRequested && !IsShuttingDown)
            {
                OnPropertyChanged(nameof(LogSaveDirectory));
                OnPropertyChanged(nameof(LogDirectoryInput));
                OnPropertyChanged(nameof(LogDirectoryError));
                OnPropertyChanged(nameof(LogDirectoryErrorDetail));
                NotifyLogDirectoryValidationState();
            }
        }
    }

    private void NotifyLogDirectoryValidationState()
    {
        OnPropertyChanged(nameof(LogFolderSummary));
        OnPropertyChanged(nameof(LogFolderPrefix));
        OnPropertyChanged(nameof(LogFolderSuffix));
        OnPropertyChanged(nameof(FileLoggingToolTip));
        OnPropertyChanged(nameof(FileLoggingToolbarToolTip));
        OnPropertyChanged(nameof(CanEditLogSaveDirectory));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanToggleConnection));
        ToggleFileLoggingCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        SaveProfileCommand.NotifyCanExecuteChanged();
    }

    private void ClearPendingLogStartSettings()
    {
        if (_pendingLogStartSettings.Count == 0)
        {
            return;
        }

        _pendingLogStartSettings.Clear();
        RefreshSettingsApplyStatusProperties();
    }

    private void ClearPendingSettings()
    {
        _pendingReconnectSettings.Clear();
        _pendingRestartSettings.Clear();
        _pendingLogStartSettings.Clear();
        RefreshSettingsApplyStatusProperties();
    }
}

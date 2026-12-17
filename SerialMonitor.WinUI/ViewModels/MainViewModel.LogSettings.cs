using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    // The saved alias of this window's selected port, supplied by the naming UI.
    internal string WindowAlias { get; set; } = string.Empty;

    private readonly LogDirectoryValidator _logDirectoryValidator = new();
    private readonly CancellationTokenSource _settingsValidationCancellation = new();
    private readonly HashSet<string> _pendingLogStartSettings = new(StringComparer.Ordinal);
    private bool _isLogSaveDirectoryValidating;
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

    public int PendingLogStartSettingsCount => _pendingLogStartSettings.Count;

    public async Task<bool> SetLogSaveDirectoryAsync(string? directory)
    {
        if (!CanEditLogSaveDirectory)
        {
            OnPropertyChanged(nameof(LogSaveDirectory));
            return false;
        }

        var normalized = directory?.Trim() ?? string.Empty;
        if (string.Equals(_currentLogSettings.SaveDirectory, normalized, StringComparison.Ordinal))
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
            if (cancellationToken.IsCancellationRequested || version != _logDestinationVersion || !CanEditLogFileName)
            {
                return false;
            }

            if (!result.IsValid)
            {
                RecordSettingsValidationError(result.Error);
                return false;
            }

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
            RecordSettingsValidationError($"Log folder validation failed: {ex.Message}");
            return false;
        }
        finally
        {
            _isLogSaveDirectoryValidating = false;
            if (!cancellationToken.IsCancellationRequested)
            {
                OnPropertyChanged(nameof(LogSaveDirectory));
                NotifyLogDirectoryValidationState();
            }
        }
    }

    private void NotifyLogDirectoryValidationState()
    {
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

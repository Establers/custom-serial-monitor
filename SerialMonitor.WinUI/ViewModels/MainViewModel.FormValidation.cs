using System.Globalization;
using System.Runtime.CompilerServices;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private string _hexTimeoutError = string.Empty;
    private string _logMemoryError = string.Empty;
    private string _logRotationError = string.Empty;

    public string HexTimeoutError
    {
        get => _hexTimeoutError;
        private set => SetNumberError(ref _hexTimeoutError, value);
    }

    public string LogMemoryError
    {
        get => _logMemoryError;
        private set => SetNumberError(ref _logMemoryError, value);
    }

    public string LogRotationError
    {
        get => _logRotationError;
        private set => SetNumberError(ref _logRotationError, value);
    }

    private void SetNumberError(ref string field, string value, [CallerMemberName] string? name = null)
    {
        // Correcting an input to its existing value does not trigger RecordSettingsChange.
        if (value.Length == 0 && !string.IsNullOrEmpty(field) && _lastSettingsApplyError == field)
        {
            _lastSettingsApplyError = _lastSettingsApplyStatus = string.Empty;
            RefreshSettingsApplyStatusProperties();
        }
        SetProperty(ref field, value, name);
    }

    private string ValidateFormNumber(string? input, long minimum, long maximum, string unit,
        long applied, out int value)
    {
        if (int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
            value >= minimum && value <= maximum) return string.Empty;

        var message = UiText.Format("FormNumberRange",
            "Enter a whole number from {0:N0} to {1:N0} {2}. Current value: {3:N0} {2}.",
            minimum, maximum, unit, applied);
        RecordSettingsValidationError(message);
        return message;
    }

    // A two-way TextBox ignores synchronous source updates inside its own LostFocus commit.
    private void RestoreNumberText(string propertyName)
    {
        if (IsShuttingDown) return;
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (!IsShuttingDown) OnPropertyChanged(propertyName);
        });
    }
}

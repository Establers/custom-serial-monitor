using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;
using Windows.System;

namespace SerialMonitor.WinUI.Views;

internal sealed class ShortcutRecorder : UserControl
{
    private readonly Button _recordButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _recordLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _clearButton = new() { Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _error = new() { Style = (Style)Application.Current.Resources["CompactDialogErrorTextStyle"] };
    private readonly HashSet<VirtualKey> _consumedKeys = new();
    private readonly Func<string, string?> _validateShortcut;
    private bool _isRecording;
    private string? _shortcut;

    public ShortcutRecorder(string? shortcut, Func<string, string?> validateShortcut)
    {
        _shortcut = shortcut;
        _validateShortcut = validateShortcut;
        _recordButton.Style = _clearButton.Style = (Style)Application.Current.Resources["CompactDialogButtonStyle"];
        _recordButton.HorizontalContentAlignment = HorizontalAlignment.Left;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = "\uE765", FontSize = 14 });
        content.Children.Add(_recordLabel);
        _recordButton.Content = content;
        var hint = UiText.Get("ShortcutCaptureHint", "Choose an unused key such as F1. Press Esc to cancel.");
        AppToolTipService.SetToolTip(_recordButton, hint);
        AutomationProperties.SetHelpText(_recordButton, hint);
        _recordButton.Click += (_, _) =>
        {
            _isRecording = true;
            ShowError(null);
            RefreshButtons();
            _recordButton.Focus(FocusState.Programmatic);
        };
        _recordButton.LostFocus += (_, _) => ResetRecording();
        _clearButton.Content = UiText.Get("ShortcutCaptureClear", "Clear");
        AutomationProperties.SetName(_clearButton, UiText.Get("ShortcutCaptureClearName", "Clear shortcut"));
        _clearButton.Click += (_, _) =>
        {
            _shortcut = null;
            CancelRecording();
            _recordButton.Focus(FocusState.Programmatic);
        };

        var buttons = new Grid();
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.Children.Add(_recordButton);
        Grid.SetColumn(_clearButton, 1);
        buttons.Children.Add(_clearButton);
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(buttons);
        panel.Children.Add(_error);
        Content = panel;

        // Preview input is handled before the dialog's Escape/Enter actions and
        // application shortcuts, so recording cannot save, close, or send TX.
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Unloaded += (_, _) => ResetRecording();
        CancelRecording();
    }

    public string? Shortcut => _shortcut;

    public void ShowError(string? message)
    {
        _error.Text = message ?? string.Empty;
        _error.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // Keep repeated key-downs consumed until key-up, even after committing.
        if (_consumedKeys.Contains(args.Key))
        {
            args.Handled = true;
            return;
        }
        if (!_isRecording)
        {
            return;
        }

        args.Handled = true;
        _consumedKeys.Add(args.Key);
        if (AppShortcuts.Matches(AppShortcutAction.EditorCancel, args.Key))
        {
            CancelRecording();
            return;
        }

        if (SavedCommandShortcut.IsModifierKey(args.Key))
        {
            return;
        }

        var gesture = SavedCommandShortcut.CreateGestureText(args.Key);
        if (ShortcutReservations.Find(gesture) is { } reservation)
        {
            ShowError(reservation.FormatUiError(gesture!));
            return;
        }

        var shortcut = SavedCommandShortcut.CreateText(args.Key);
        if (shortcut is null)
        {
            ShowError(UiText.Get("ShortcutCaptureUnsupported",
                "Use an unused single key, Ctrl+digit or Alt+letter/digit. Esc cancels."));
            return;
        }

        if (_validateShortcut(shortcut) is { } conflict)
        {
            ShowError(conflict);
            return;
        }

        _shortcut = shortcut;
        CancelRecording();
    }

    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs args)
    {
        // In particular, Space/Enter must not click the record button on release.
        if (_consumedKeys.Remove(args.Key) || _isRecording)
        {
            args.Handled = true;
        }
    }

    private void CancelRecording()
    {
        _isRecording = false;
        ShowError(string.IsNullOrWhiteSpace(_shortcut) ? null
            : ShortcutReservations.Find(_shortcut) is { } reservation ? reservation.FormatUiError(_shortcut)
            : _validateShortcut(_shortcut));
        RefreshButtons();
    }

    private void ResetRecording()
    {
        // Focus can leave the window before the corresponding key-up arrives.
        _consumedKeys.Clear();
        CancelRecording();
    }

    private void RefreshButtons()
    {
        _recordLabel.Text = _isRecording
            ? UiText.Get("ShortcutCaptureListening", "Press a shortcut… (Esc to cancel)")
            : string.IsNullOrWhiteSpace(_shortcut)
                ? UiText.Get("ShortcutCaptureIdle", "Set shortcut")
                : _shortcut;
        AutomationProperties.SetName(_recordButton, _recordLabel.Text);
        _clearButton.Visibility = string.IsNullOrWhiteSpace(_shortcut) ? Visibility.Collapsed : Visibility.Visible;
    }
}

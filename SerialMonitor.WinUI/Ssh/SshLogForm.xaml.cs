using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

public sealed partial class SshLogForm : UserControl
{
    private readonly Window _window;
    private readonly Func<string, Task> _start;
    private readonly Flyout _flyout;
    private bool _busy, _closing;

    internal SshLogForm(Window window, SshProfile profile, string folder, Func<string, Task> start)
    {
        (_window, _start) = (window, start);
        InitializeComponent();
        Header.SetTarget("\uE7C8", "SSH Log", profile);
        AutomationProperties.SetName(Header, UiText.Get("SshLogTitle", "SSH output log"));
        AppToolTipService.SetToolTip(FolderLabel, UiText.Get("SshLogDirectory", "Save folder"));
        AutomationProperties.SetLabeledBy(SshLogDirectory, FolderLabel);
        SshLogDirectory.Text = folder;
        SshUi.LabelIcon(SshLogBrowse, UiText.Get("SshBrowse", "Browse"));
        Note.Text = UiText.Get("SshLogHint", "All new device output is saved as-is to a .log file.");
        SshUi.LabelIcon(Dismiss, UiText.Get("DialogCancel", "Cancel"));
        SshUi.LabelIcon(SshLogStart, UiText.Get("SshLogStart", "Start logging"));
        Dismiss.Click += (_, _) => Close();
        SshLogStart.Click += async (_, _) => await StartAsync();
        // Check the edit synchronously. A late TextChanged after pressing
        // Enter could otherwise clear an error returned by the filesystem.
        SshLogDirectory.TextChanging += (_, _) => ValidateFolder();
        ValidateFolder();
        _flyout = new Flyout
        {
            Content = this, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterStyle = SshUi.Style("CompactFlyoutPresenterStyle")
        };
        _flyout.Opened += (_, _) =>
        {
            SshLogDirectory.Focus(FocusState.Programmatic);
            SshLogDirectory.SelectAll();
        };
        // Opening the system folder picker can move focus outside the popup.
        _flyout.Closing += (_, e) => e.Cancel = _busy && !_closing;
        _flyout.Closed += (_, _) =>
        {
            _closing = true;
            _flyout.Content = null;
            Closed?.Invoke();
        };
    }

    internal event Action? Closed;

    internal void Show(Button anchor)
    {
        Width = Math.Min(368, Math.Max(240, anchor.XamlRoot.Size.Width - 48));
        _flyout.ShowAt(anchor);
    }

    internal void Close()
    {
        _closing = true;
        _flyout.Hide();
    }

    private void ValidateFolder()
    {
        var valid = Path.IsPathFullyQualified(SshLogDirectory.Text.Trim());
        SshLogStart.IsEnabled = !_busy && valid;
        AppToolTipService.SetToolTip(SshLogProblem, "");
        SshLogProblem.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        if (!valid) SshLogProblem.Text = UiText.Get("SshLogPathHint", "Enter a full path or browse for a folder.");
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _closing) return;
        _busy = true;
        SshLogDirectory.IsReadOnly = true;
        SshLogBrowse.IsEnabled = SshLogStart.IsEnabled = Dismiss.IsEnabled = false;
        SshLogProblem.Visibility = Visibility.Collapsed;
        try { await action(); }
        catch (Exception ex)
        {
            if (_closing) return;
            SshLogProblem.Text = UiText.Get("SshLogFolderError", "Can't use this folder. Choose another folder.");
            AppToolTipService.SetToolTip(SshLogProblem, ex.Message);
            SshLogProblem.Visibility = Visibility.Visible;
            SshLogDirectory.Focus(FocusState.Programmatic);
        }
        finally
        {
            _busy = false;
            SshLogDirectory.IsReadOnly = false;
            SshLogBrowse.IsEnabled = Dismiss.IsEnabled = true;
            SshLogStart.IsEnabled = Path.IsPathFullyQualified(SshLogDirectory.Text.Trim());
        }
    }

    private async void BrowseClick(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
        if (await picker.PickSingleFolderAsync() is { } folder && !_closing)
            SshLogDirectory.Text = folder.Path;
        ValidateFolder();
    });

    private async void DirectoryKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!AppShortcuts.Matches(AppShortcutAction.EditorConfirm, args.Key)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown) await StartAsync();
    }

    private Task StartAsync() => !SshLogStart.IsEnabled ? Task.CompletedTask : RunAsync(async () =>
    {
        await _start(SshLogDirectory.Text.Trim());
        Close();
    });
}

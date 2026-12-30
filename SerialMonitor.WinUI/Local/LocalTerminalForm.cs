using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed class LocalTerminalForm
{
    private readonly ComboBox _shell = MainWindow.TabSelector("LocalShell");
    private readonly TextBox _directory = Input("LocalDirectory", max: 4096);
    private readonly TextBox _name = Input("LocalName", max: 64);
    private readonly TextBlock _error = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly SerialTabWindow _window;
    private readonly CheckBox _useDefault = new()
    {
        Name = "TerminalUseDefault", Content = UiText.Get("TerminalUseDefault", "Use as default terminal"),
        Style = SshUi.Style("CompactCheckBoxStyle")
    };
    private bool _busy, _closed;
    internal StackPanel Panel { get; } = new() { MinWidth = 320, Spacing = 7 };
    internal event Action? Changed;

    private bool ValidPath => string.IsNullOrWhiteSpace(_directory.Text) || Path.IsPathFullyQualified(_directory.Text.Trim());
    internal LocalProfile? Profile => !_busy && _shell.SelectedItem is LocalShell shell && ValidPath
        ? new(shell, _directory.Text.Trim(), _name.Text.Trim()) : null;

    internal LocalTerminalForm(SerialTabWindow window, LocalProfile? initial = null)
    {
        _window = window;
        _shell.PlaceholderText = UiText.Get("TerminalDetecting", "Finding terminals…");
        _shell.DisplayMemberPath = nameof(LocalShell.Name);
        _directory.PlaceholderText = UiText.Get("TerminalAppFolder", "Application folder");
        AppToolTipService.SetToolTip(_directory, AppContext.BaseDirectory);
        _directory.Text = initial?.Directory ?? "";
        _name.Text = initial?.Name ?? "";
        var browse = SshTool.Create("LocalBrowse", SshTool.Folder, UiText.Get("LocalBrowse", "Choose working folder"));
        browse.Click += Browse;
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("LocalShell", "Terminal type"), _shell));
        Panel.Children.Add(CompactForm.Row("", _useDefault, shortLabel: true));
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("LocalDirectory", "Start in"), _directory, browse));
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("SshNameOptional", "Tab name (optional)"), _name));
        Panel.Children.Add(_error);
        _directory.TextChanged += (_, _) =>
        {
            AppToolTipService.SetToolTip(_directory, string.IsNullOrWhiteSpace(_directory.Text)
                ? AppContext.BaseDirectory : _directory.Text.Trim());
            Validate();
        };
        _shell.SelectionChanged += (_, _) =>
        {
            var selected = _shell.SelectedItem as LocalShell;
            _useDefault.IsChecked = selected is not null && selected == window.Shells.Default;
            _useDefault.IsEnabled = selected is not null && selected != window.Shells.Default;
            _name.PlaceholderText = selected?.Name ?? "";
            AppToolTipService.SetToolTip(_shell, selected?.Executable);
            Validate();
        };
        _ = PopulateAsync(initial);
    }

    private async Task PopulateAsync(LocalProfile? initial)
    {
        _busy = true;
        _useDefault.IsEnabled = false;
        string? error = null;
        try
        {
            await _window.Shells.LoadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (_closed) return;
            var shells = _window.Shells.Items;
            _shell.ItemsSource = shells;
            _shell.SelectedItem = initial is null ? _window.Shells.Default :
                shells.FirstOrDefault(s => s.Kind == initial.Shell.Kind);
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                _shell.PlaceholderText = UiText.Get("LocalSelectShell", "Select an available terminal.");
                Validate(error);
            }
        }
    }

    private void Validate(string? message = null)
    {
        if (_closed) return;
        _error.Text = message ?? (!_busy && _shell.SelectedItem is null ? UiText.Get("LocalSelectShell", "Select an available terminal.") :
            !ValidPath ? UiText.Get("LocalFullPath", "Enter a full folder path.") : "");
        _error.Visibility = _error.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
    }

    internal void Attach(ContentDialog dialog, Func<bool> selected)
    {
        dialog.PrimaryButtonClick += Confirm;
        dialog.SecondaryButtonClick += Confirm;
        dialog.Closed += (_, _) => _closed = true;

        async void Confirm(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            if (!selected()) return;
            if (Profile is not { } profile) { args.Cancel = true; return; }
            var wait = args.GetDeferral();
            var save = _useDefault.IsEnabled && _useDefault.IsChecked == true;
            try
            {
                if (sender.Content is Control content) content.IsEnabled = false;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                // Never stop a working terminal just to discover that the replacement cannot start.
                if (!await Task.Run(() => Directory.Exists(profile.WorkingDirectory)).WaitAsync(deadline.Token))
                    Reject(UiText.Get("TerminalFolderNotFound", "Check the starting folder."));
                else if (!await Task.Run(() => File.Exists(profile.Shell.Executable)).WaitAsync(deadline.Token))
                    Reject(UiText.Get("LocalSelectShell", "Select an available terminal."));
                else if (_closed || !selected() || Profile != profile) args.Cancel = true;
                else if (save) await _window.Shells.SetDefaultAsync(profile.Shell, deadline.Token).WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) { Reject(UiText.Get("TerminalTimeout", "The operation timed out. Try again.")); }
            catch (Exception ex) { Reject(ex.Message); }
            finally
            {
                if (sender.Content is Control content) content.IsEnabled = true;
                wait.Complete();
            }

            void Reject(string message)
            {
                args.Cancel = true;
                Validate(message);
            }
        }
    }

    private async void Browse(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        _busy = true;
        Validate();
        string? error = null;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_window));
            if (await picker.PickSingleFolderAsync() is { } folder && Panel.IsLoaded)
                _directory.Text = folder.Path;
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _busy = false;
            if (Panel.IsLoaded) Validate(error);
        }
    }
}

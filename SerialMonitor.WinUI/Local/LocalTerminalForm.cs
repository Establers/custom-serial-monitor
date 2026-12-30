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
    private readonly Window _window;
    private bool _busy;
    internal StackPanel Panel { get; } = new() { MinWidth = 320, Spacing = 7 };
    internal event Action? Changed;

    internal LocalProfile? Profile => !_busy && _shell.SelectedItem is LocalShell shell && _error.Text.Length == 0
        ? new(shell, _directory.Text.Trim(), _name.Text.Trim()) : null;

    internal LocalTerminalForm(Window window, LocalProfile? initial = null)
    {
        _window = window;
        var shells = LocalShell.Installed();
        _shell.ItemsSource = shells;
        _shell.DisplayMemberPath = nameof(LocalShell.Name);
        _shell.SelectedItem = initial is null ? shells.FirstOrDefault() :
            shells.FirstOrDefault(s => s == initial.Shell);
        _directory.PlaceholderText = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _directory.Text = initial?.Directory ?? "";
        _name.Text = initial?.Name ?? "";
        var browse = SshTool.Create("LocalBrowse", SshTool.Folder, UiText.Get("LocalBrowse", "Choose working folder"));
        browse.Click += Browse;
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("LocalShell", "Shell"), _shell));
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("LocalDirectory", "Start in"), _directory, browse));
        Panel.Children.Add(MainWindow.ConnectionField(UiText.Get("SshNameOptional", "Tab name (optional)"), _name));
        Panel.Children.Add(_error);
        _directory.TextChanged += (_, _) => Validate();
        _shell.SelectionChanged += (_, _) => Validate();
        Validate();
    }

    private void Validate(string? message = null)
    {
        _name.PlaceholderText = (_shell.SelectedItem as LocalShell)?.Name ?? "";
        var path = _directory.Text.Trim();
        _error.Text = message ?? (_shell.SelectedItem is null ? UiText.Get("LocalSelectShell", "Select an installed shell.") :
            path.Length > 0 && !Path.IsPathFullyQualified(path) ? UiText.Get("LocalFullPath", "Enter a full folder path.") : "");
        _error.Visibility = _error.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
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

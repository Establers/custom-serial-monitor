using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private SshProfileStore _sshProfiles = null!;
    internal TerminalShells Shells { get; private set; } = null!;
    internal WindowAutomationPolicy TerminalPolicy => _group.AutomationPolicy;
    internal TerminalAccessSettings TerminalAccess { get; private set; } = null!;
    internal SshProfileStore SshProfiles => _sshProfiles;
    private readonly record struct ClosedTab(SerialTabSettings? Serial, SshProfile? Ssh, LocalProfile? Local);

    private async Task ConfigureNewAsync(IConnectionTab current, SerialTabSettings draft)
    {
        var serial = (current as MainWindow)?.Model ?? _group.Tabs.FirstOrDefault();
        var mock = serial?.ShowMockTestPort ?? _group.Library.UiSettings.ShowMockTestPort;
        var panel = new StackPanel { Spacing = 8, MinWidth = 320, Padding = new Thickness(0, 0, 8, 0) };
        var serialButton = new RadioButton
        {
            Name = "NewSerialTab", Content = UiText.Get("TabSerial", "Serial"),
            Style = SshUi.Style("CompactModeRadioButtonStyle"), IsChecked = true
        };
        var sshButton = new RadioButton { Name = "NewSshTab", Content = "SSH", Style = SshUi.Style("CompactModeRadioButtonStyle") };
        var localButton = new RadioButton
        {
            Name = "NewLocalTab", Content = UiText.Get("TabLocal", "Terminal"),
            Style = SshUi.Style("CompactModeRadioButtonStyle")
        };
        serialButton.HorizontalAlignment = sshButton.HorizontalAlignment = localButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        var modes = MainWindow.TabFieldPair(serialButton, sshButton);
        modes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        Grid.SetColumn(localButton, 2);
        modes.Children.Add(localButton);
        modes.ColumnSpacing = 4;
        modes.Width = 194;
        modes.HorizontalAlignment = HorizontalAlignment.Left;
        var shortcuts = new ContentPresenter { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(WithActions(modes, shortcuts));

        var fields = new StackPanel { Spacing = 7 };
        panel.Children.Add(fields);
        var port = MainWindow.TabSelector("TabPort");
        port.PlaceholderText = UiText.Get("TabChoosePort", "Choose a port");
        port.ItemsSource = serial?.PortNames;
        var baud = MainWindow.TabSelector("TabBaud");
        baud.ItemsSource = MainViewModel.CreateBaudRates(draft.Serial.BaudRate);
        baud.SelectedItem = draft.Serial.BaudRate;
        var mode = MainWindow.TabSelector("TabMode");
        mode.ItemsSource = new[] { RxDisplayMode.Terminal, RxDisplayMode.Hex };
        if (current is MainWindow page) mode.ItemTemplate = page.ModeTemplate;
        mode.SelectedItem = draft.Display.RxDisplayMode;
        AppToolTipService.SetToolTip(mode, UiText.Get("TabModeTip", "Terminal sends and receives text. HEX sends and displays exact bytes."));
        var format = new MainWindow.TabSerialFormat(SerialPortConfiguration.FromSettings(draft.Serial), true);
        fields.Children.Add(MainWindow.ConnectionField(UiText.Get("TabPortLabel", "Port"), port));
        fields.Children.Add(MainWindow.ConnectionField(UiText.Get("TabBaudLabel", "Baud rate"), baud));
        fields.Children.Add(MainWindow.ConnectionField(UiText.Get("TabModeLabel", "RX / TX mode"), mode));
        fields.Children.Add(format.Panel);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        fields.Children.Add(error);
        var dialog = Dialog(_layout, UiText.Get("TabNewConnection", "New tab"), Scroll(_layout, panel),
            UiText.Get("ActionConnect", "Connect"));
        // Keep the same footprint when switching protocols or wrapping a validation message.
        dialog.Resources["ContentDialogMinWidth"] = dialog.Resources["ContentDialogMaxWidth"] = 360d;
        dialog.SecondaryButtonText = UiText.Get("TabCreateOnly", "Create tab");
        SshConnectionForm? ssh = null;
        LocalTerminalForm? local = null;
        void Update()
        {
            var isLocal = localButton.IsChecked == true;
            dialog.DefaultButton = sshButton.IsChecked == true || isLocal ? ContentDialogButton.Primary : ContentDialogButton.Secondary;
            dialog.PrimaryButtonText = isLocal ? UiText.Get("LocalOpen", "Open") : UiText.Get("ActionConnect", "Connect");
            if (local is not null) local.Panel.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
            if (sshButton.IsChecked == true)
            {
                if (ssh is null)
                {
                    ssh = new SshConnectionForm(this, _sshProfiles);
                    ssh.Changed += Update;
                    shortcuts.Content = ssh.Shortcuts;
                    panel.Children.Add(ssh.Panel);
                }
                fields.Visibility = Visibility.Collapsed;
                shortcuts.Visibility = ssh.Panel.Visibility = Visibility.Visible;
                dialog.IsPrimaryButtonEnabled = ssh.CanConnect;
                dialog.IsSecondaryButtonEnabled = ssh.Profile.IsValid();
                return;
            }
            if (ssh is not null && ssh.Panel.Visibility == Visibility.Visible)
            {
                ssh.ClearSecret();
                shortcuts.Visibility = ssh.Panel.Visibility = Visibility.Collapsed;
            }
            if (isLocal)
            {
                if (local is null)
                {
                    local = new LocalTerminalForm(this);
                    local.Attach(dialog, () => localButton.IsChecked == true);
                    local.Changed += Update;
                    panel.Children.Add(local.Panel);
                }
                fields.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = local.Profile is not null;
                return;
            }
            fields.Visibility = Visibility.Visible;
            var selected = MainWindow.SelectedTabPort(port);
            var issue = serial?.PortSetupError(selected, true);
            error.Text = issue ?? "";
            error.Visibility = issue is null ? Visibility.Collapsed : Visibility.Visible;
            var valid = baud.SelectedItem is int && mode.SelectedItem is RxDisplayMode;
            dialog.IsPrimaryButtonEnabled = valid && selected is not null && issue is null;
            dialog.IsSecondaryButtonEnabled = valid;
        }
        using var closed = new CancellationTokenSource();
        async Task RefreshAsync()
        {
            try
            {
                if (serial is not null) await serial.RefreshPortsAsync(closed.Token);
                else
                {
                    var ports = await SerialService.ScanPortsAsync(closed.Token);
                    if (closed.IsCancellationRequested) return;
                    var selected = port.SelectedItem;
                    port.ItemsSource = MainViewModel.NormalizePortList(ports, mock);
                    port.SelectedItem = selected;
                }
                if (!closed.IsCancellationRequested) Update();
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
            catch (Exception ex) { if (!closed.IsCancellationRequested) current.ReportError(ex.Message); }
        }
        port.DropDownOpened += async (_, _) => await RefreshAsync();
        port.SelectionChanged += (_, _) => Update();
        baud.SelectionChanged += (_, _) => Update();
        mode.SelectionChanged += (_, _) => Update();
        sshButton.Checked += (_, _) => Update();
        serialButton.Checked += (_, _) => Update();
        localButton.Checked += (_, _) => Update();
        void PortStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainViewModel.SelectedPortAvailable) or nameof(MainViewModel.CanConnect))
                Update();
        }
        ContentDialogResult result;
        if (serial is not null) serial.PropertyChanged += PortStateChanged;
        try
        {
            Update();
            _ = RefreshAsync();
            result = await current.ShowDialogAsync(dialog);
        }
        finally
        {
            if (serial is not null) serial.PropertyChanged -= PortStateChanged;
            closed.Cancel();
        }
        var login = ssh?.TakeLogin();
        if (result == ContentDialogResult.None || Blocked || current != _active) return;
        var connect = result == ContentDialogResult.Primary;
        if (localButton.IsChecked == true)
        {
            if (local?.Profile is { } profile) OpenLocal(profile, connect);
            return;
        }
        if (sshButton.IsChecked == true && ssh is not null)
        {
            if (ssh.Profile.IsValid()) OpenSsh(ssh.Profile, connect ? login : null);
            return;
        }

        var selectedPort = MainWindow.SelectedTabPort(port);
        if (baud.SelectedItem is not int selectedBaud || mode.SelectedItem is not RxDisplayMode selectedMode) return;
        if (connect && (selectedPort is null || serial?.PortSetupError(selectedPort, true) is not null))
        {
            current.ReportError(UiText.Get("TabCheckPort", "Check the selected port and try again."));
            return;
        }
        draft.Serial.PortName = MainViewModel.GetActualPortName(selectedPort) ?? "";
        (format.Configuration with { BaudRate = selectedBaud }).ApplyTo(draft.Serial);
        draft.Display.RxDisplayMode = selectedMode;
        draft.Display.ShowMockTestPort = mock;
        await OpenSerialAsync(draft, connect);
    }

    internal void RefreshSshHeaders()
    {
        foreach (var tab in _items.Keys.OfType<SshTab>()) tab.RefreshHeader();
    }

    private Task? _sshSettingsLoad;
    internal SshPreferences SshSettings { get; private set; } = new();

    internal Task EnsureSshSettingsAsync() => _sshSettingsLoad ??= LoadSshSettingsAsync();

    private async Task LoadSshSettingsAsync()
    {
        try { SshSettings = await Task.Run(() => _sshProfiles.LoadPreferencesAsync(CancellationToken.None)); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("SSH.Settings", ex);
            if (_active is SshTab tab) tab.ReportError(ex.Message);
        }
    }

    internal async Task SaveSshSettingsAsync(SshPreferences value)
    {
        await Task.Run(() => _sshProfiles.SavePreferencesAsync(value, CancellationToken.None));
        SshSettings = value;
        foreach (var tab in _items.Keys.OfType<SshTab>()) tab.SettingsChanged();
        foreach (var tab in _items.Keys.OfType<LocalTerminalTab>()) tab.ApplyAppearance();
    }

    private void OpenLocal(LocalProfile profile, bool start)
    {
        var view = new LocalTerminalTab(this, profile);
        AttachTerminal(view, () => (view.HeaderIndicator, view.HeaderCaption, $"{view.TabLabel} · {view.Status}"),
            () => view.Profile.Name, view.Rename, () => OpenLocal(view.Profile, false));
        Select(view);
        if (start) view.Start();
    }

    internal void OpenTerminal(LocalTerminalTab source, LocalShell shell)
    {
        if (Blocked || !ReferenceEquals(source, _active) || !Shells.Items.Contains(shell)) return;
        try { OpenLocal(new(shell, ""), true); }
        catch (Exception ex) { Report(ex); }
    }

    private void OpenSsh(SshProfile profile, SshLogin? login)
    {
        var view = new SshTab(this, _sshProfiles, profile);
        AttachTerminal(view, () =>
        {
            var address = view.Profile.Name.Length == 0 ? "" : $" · {view.Profile.DisplayAddress()}";
            return (view.Indicator, SshTabText.Caption(view.Profile), $"{view.TabLabel}{address} · {view.Status}");
        }, () => view.Profile.Name, view.Rename, () => OpenSsh(view.Profile, null));
        RefreshSshHeaders();
        Select(view);
        if (login is { } credentials) view.Connect(credentials);
    }

    private void AttachTerminal(IConnectionTab view, Func<(string Indicator, string Caption, string Title)> describe,
        Func<string> currentName, Action<string> rename, Action duplicate)
    {
        var item = ConnectionTabItem(view);
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 6, 0) };
        var caption = TabCaption();
        var header = WithActions(dot, caption);
        header.ColumnSpacing = 0;
        header.ColumnDefinitions[0].Width = GridLength.Auto;
        header.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        item.Header = header;
        view.RefreshHeader = () =>
        {
            var (indicator, label, title) = describe();
            dot.Style = SshUi.Style(indicator);
            caption.Text = label;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, title);
            AppToolTipService.SetToolTip(item, title);
            if (ReferenceEquals(_active, view)) Title = $"{view.TabLabel} - Serial Monitor";
        };
        AttachPage(view, item, static () => { }, async () =>
        {
            if (Blocked) return;
            Select(view);
            var name = Input(view is SshTab ? "SshRename" : "LocalRename", currentName(), 64);
            var field = CompactForm.Row(UiText.Get("DialogName", "Name"), name, shortLabel: true);
            if (await ConfirmAsync(UiText.Get("TabRename", "Rename tab"), field, UiText.Get("SerialTabApply", "Apply")))
                rename(name.Text.Trim());
        }, () => { if (!Blocked) duplicate(); });
    }
}

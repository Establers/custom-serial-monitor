using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    internal Action RefreshHeader { get; set; } = () => { };
    internal Action ReleaseHeader { get; set; } = () => { };
    internal uint NotificationId => _trayNotifier.IconId;
    internal Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) => ShowWindowDialogAsync(dialog);

    private object SharedEditTitle(string title, Func<MainViewModel, bool> uses)
    {
        if (_viewModel.TabGroup is not { } group) return title;
        var peers = group.Tabs.Where(v => v != _viewModel && uses(v)).ToArray();
        if (peers.Length == 0) return title;
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        var notice = "함께 사용하는 탭 · " + string.Join(", ", peers.Select(v => v.TabLabel));
        if (peers.Any(v => v.IsSequenceRunning))
            notice += "\n실행 중인 시퀀스는 기존 내용으로 계속됩니다.";
        panel.Children.Add(new TextBlock { Text = notice, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    internal enum TabSetupAction { Cancel, Apply, Connect }

    internal async Task ShowTabSettingsAsync()
    {
        if (await ConfigureTabAsync(null) == TabSetupAction.Connect)
            ConnectConfiguredPort(_viewModel.SelectedActualPortName);
    }

    internal void ConnectConfiguredPort(string port)
    {
        if (IsClosingOrClosed || _backgroundTab || _viewModel.SelectedActualPortName != port ||
            _viewModel.IsConnected) return;
        if (_viewModel.ConnectCommand.CanExecute(null))
            _viewModel.ConnectCommand.Execute(null);
        else
            _viewModel.ReportDialogError(_viewModel.PortSetupError(port, false)
                ?? UiText.Get("TabCheckPort", "Check the selected port and try again."));
    }

    // Keep the draft detached. Selecting a mode can clear the terminal and changing baud can reconfigure a live device.
    internal async Task<TabSetupAction> ConfigureTabAsync(SerialTabSettings? pending)
    {
        var vm = _viewModel;
        if (IsClosingOrClosed || vm.TabGroup is not { } group || !vm.TabReady) return TabSetupAction.Cancel;
        var revision = group.Revision;
        var connection = vm.ConnectionRevision;
        var initialPort = vm.SelectedPort;
        var initialMode = vm.SelectedRxDisplayMode;
        var initialSerial = pending is null ? vm.SerialConfiguration : SerialPortConfiguration.FromSettings(pending.Serial);
        var creating = pending is not null;
        var canConnect = creating || vm.CanEditConnectionSettings;
        var form = CreateDialogPanel();
        form.Spacing = 8;
        form.Padding = new Thickness(0, 0, 8, 0);
        var port = TabSelector("TabPort");
        port.PlaceholderText = UiText.Get("TabChoosePort", "Choose a port");
        port.IsEnabled = canConnect;
        port.ItemsSource = vm.PortNames;
        if (!creating) port.SelectedItem = initialPort;
        port.DropDownOpened += PortComboBox_DropDownOpened;
        var baud = TabSelector("TabBaud");
        baud.IsEnabled = creating || vm.CanEditSerialParameters;
        baud.ItemsSource = vm.BaudRates;
        baud.SelectedItem = initialSerial.BaudRate;
        var mode = TabSelector("TabMode");
        mode.IsEnabled = creating || vm.CanChangeTerminalMode;
        mode.ItemTemplate = (DataTemplate)Root.Resources["DisplayModeComboBoxItemTemplate"];
        AppToolTipService.SetToolTip(mode, UiText.Get("TabModeTip", "Terminal sends and receives text. HEX sends and displays exact bytes."));
        mode.ItemsSource = vm.RxDisplayModes;
        mode.SelectedItem = pending?.Display.RxDisplayMode ?? initialMode;
        form.Children.Add(CreateDialogField(UiText.Get("TabPortLabel", "Port"), port));
        form.Children.Add(TabFieldPair(
            CreateDialogField(UiText.Get("TabBaudLabel", "Baud rate"), baud),
            CreateDialogField(UiText.Get("TabModeLabel", "RX / TX mode"), mode)));
        var format = new TabSerialFormat(vm, initialSerial, baud.IsEnabled);
        form.Children.Add(format.Panel);
        var hint = CreateDialogHint(UiText.Get("TabModeReset", "Changing mode clears the log view and results. Saved logs are kept."));
        form.Children.Add(hint);
        var error = CreateDialogErrorText();
        form.Children.Add(error);
        if (!creating && vm.IsConnected)
            form.Children.Add(CreateDialogHint(UiText.Get("TabDisconnectFirst", "Disconnect to change ports.")));

        CheckBox? arm = null;
        ComboBox? templates = null;
        if (!creating)
        {
            if (vm.IsConnected && vm.CommandSequences.Count > 0)
            {
                arm = new CheckBox
                {
                    Content = UiText.Get("SerialTabArm", "Allow rules on this port to send sequences automatically"),
                    IsChecked = vm.AutoTriggersArmed, Style = (Style)Root.Resources["FormCheckBoxStyle"],
                    ContentTemplate = (DataTemplate)Root.Resources["FormCheckBoxContentTemplate"]
                };
                form.Children.Add(arm);
                form.Children.Add(CreateDialogHint(UiText.Get("SerialTabDisarm",
                    "Disconnecting or editing shared rules or sequences disables automatic sending.")));
            }
            templates = TabSelector("TabModbusTemplate");
            templates.Items.Add(UiText.Get("SerialTabKeep", "Keep current settings"));
            templates.Items.Add(UiText.Get("SerialTabSaveTemplate", "Save this tab as the shared template"));
            if (group.Library.SharedModbusTemplate is not null)
                templates.Items.Add(UiText.Get("SerialTabApplyTemplate", "Replace this tab’s settings with the shared template"));
            templates.SelectedIndex = 0;
            templates.IsEnabled = !vm.IsModbusBusy && !vm.IsAutomationBusy;
            form.Children.Add(CreateDialogField(UiText.Get("SerialTabModbus", "Modbus read groups and commands"), templates));
        }

        var apply = creating ? UiText.Get("TabCreateOnly", "Create tab") : UiText.Get("SerialTabApply", "Apply");
        var dialog = new ContentDialog
        {
            Title = creating ? UiText.Get("TabNewConnection", "New tab") : $"{vm.TabLabel} · {UiText.Get("SerialTabSettingsLabel", "Tab settings")}",
            Content = new ScrollViewer { Content = form, MaxHeight = Math.Clamp(Root.XamlRoot.Size.Height - 220, 120, 520) },
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            PrimaryButtonText = canConnect ? UiText.Get("ActionConnect", "Connect") : apply,
            SecondaryButtonText = canConnect ? apply : "",
            CloseButtonText = UiText.Get("DialogCancel", "Cancel")
        };

        void UpdateDraft()
        {
            hint.Visibility = !creating && mode.SelectedItem is RxDisplayMode value && value != initialMode
                ? Visibility.Visible : Visibility.Collapsed;
            var selected = port.SelectedItem as string;
            var issue = canConnect ? vm.PortSetupError(selected, creating) : null;
            error.Text = issue ?? "";
            error.Visibility = issue is null ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = !canConnect || selected is not null && issue is null;
        }
        port.SelectionChanged += (_, _) => UpdateDraft();
        mode.SelectionChanged += (_, _) => UpdateDraft();
        void OnStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(vm.SelectedPortAvailable) or nameof(vm.CanConnect)) UpdateDraft();
        }
        vm.PropertyChanged += OnStateChanged;
        ContentDialogResult result;
        try
        {
            UpdateDraft();
            if (canConnect) _ = vm.RefreshPortsAsync();
            result = await ShowWindowDialogAsync(dialog);
        }
        finally { vm.PropertyChanged -= OnStateChanged; }

        if (result == ContentDialogResult.None || IsClosingOrClosed || _backgroundTab || vm.IsShuttingDown ||
            mode.SelectedItem is not RxDisplayMode selectedMode || baud.SelectedItem is not int selectedBaud)
            return TabSetupAction.Cancel;
        var selectedPort = port.SelectedItem as string;
        var selectedSerial = format.Configuration with { BaudRate = selectedBaud };
        if (canConnect && result == ContentDialogResult.Primary &&
            (selectedPort is null || vm.PortSetupError(selectedPort, creating) is not null))
        {
            vm.ReportDialogError(UiText.Get("TabCheckPort", "Check the selected port and try again."));
            return TabSetupAction.Cancel;
        }
        if (pending is not null)
        {
            pending.Serial.PortName = MainViewModel.GetActualPortName(selectedPort) ?? "";
            selectedSerial.ApplyTo(pending.Serial);
            pending.Display.RxDisplayMode = selectedMode;
            pending.Display.ShowMockTestPort = vm.ShowMockTestPort;
            return result == ContentDialogResult.Primary ? TabSetupAction.Connect : TabSetupAction.Apply;
        }
        if (group.Revision != revision || group.SequenceWritePending || connection != vm.ConnectionRevision ||
            initialPort != vm.SelectedPort || initialMode != vm.SelectedRxDisplayMode || initialSerial != vm.SerialConfiguration ||
            (canConnect && !vm.CanEditConnectionSettings) || (selectedMode != initialMode && !vm.CanChangeTerminalMode) ||
            (selectedSerial != initialSerial && !vm.CanEditSerialParameters) ||
            (templates?.SelectedIndex > 0 && (vm.IsModbusBusy || vm.IsAutomationBusy)))
        {
            vm.ReportDialogError(UiText.Get("TabSettingsChanged", "Settings changed. Reopen tab settings."));
            return TabSetupAction.Cancel;
        }
        if (!await vm.ApplyTabConfigurationAsync(selectedSerial)) return TabSetupAction.Cancel;
        if (IsClosingOrClosed || vm.IsShuttingDown || connection != vm.ConnectionRevision ||
            group.Revision != revision || group.SequenceWritePending) return TabSetupAction.Cancel;
        if (canConnect && selectedPort is not null) vm.SelectedPort = selectedPort;
        if (selectedMode != initialMode) vm.SelectedRxDisplayMode = selectedMode;
        if (arm is not null) vm.AutoTriggersArmed = vm.IsConnected && arm.IsChecked == true;
        if (templates?.SelectedIndex == 1) group.Library.SharedModbusTemplate = vm.ExportModbusTemplate();
        if (templates?.SelectedIndex == 2 && group.Library.SharedModbusTemplate is { } template)
            vm.ImportModbusTemplate(template);
        return canConnect && result == ContentDialogResult.Primary ? TabSetupAction.Connect : TabSetupAction.Apply;
    }
}

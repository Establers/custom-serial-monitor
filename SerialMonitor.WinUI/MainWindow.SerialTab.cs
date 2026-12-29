using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow : IConnectionTab
{
    FrameworkElement IConnectionTab.Page => this;
    string IConnectionTab.TabLabel => Model.TabLabel;
    bool IConnectionTab.HasDialog => HasDialog;
    IReadOnlyList<string> IConnectionTab.ActiveJobs() => Model.ActiveJobs();
    void IConnectionTab.SetTabState(bool visible, bool active) => SetTabState(visible, active);
    Task IConnectionTab.ShowTabSettingsAsync() => ShowTabSettingsAsync();
    Task IConnectionTab.ShutdownTabAsync() => ShutdownTabAsync();
    void IConnectionTab.ReportError(string message) => Model.ReportDialogError(message);
    Action IConnectionTab.RefreshHeader { get; set; } = () => { };
    Action IConnectionTab.ReleaseHeader { get; set; } = () => { };
    internal DataTemplate ModeTemplate => (DataTemplate)Root.Resources["DisplayModeComboBoxItemTemplate"];
    internal uint NotificationId => _trayNotifier.IconId;
    Task<ContentDialogResult> IConnectionTab.ShowDialogAsync(ContentDialog dialog) => ShowWindowDialogAsync(dialog);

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

    internal static string? SelectedTabPort(ComboBox port) =>
        port.SelectedIndex >= 0 && port.SelectedItem is string name && !string.IsNullOrWhiteSpace(name)
            ? name : null;

    internal async Task ShowTabSettingsAsync()
    {
        if (await ConfigureTabAsync() == TabSetupAction.Connect)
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
    internal async Task<TabSetupAction> ConfigureTabAsync()
    {
        var vm = _viewModel;
        if (IsClosingOrClosed || vm.TabGroup is not { } group || !vm.TabReady) return TabSetupAction.Cancel;
        var revision = group.Revision;
        var connection = vm.ConnectionRevision;
        var initialPort = vm.SelectedPort;
        var initialMode = vm.SelectedRxDisplayMode;
        var initialEngine = vm.SelectedSerialEngine;
        var initialSerial = vm.SerialConfiguration;
        var canConnect = vm.CanEditConnectionSettings;
        var form = CreateDialogPanel();
        form.Spacing = 8;
        form.Padding = new Thickness(0, 0, 8, 0);
        var port = TabSelector("TabPort");
        port.PlaceholderText = UiText.Get("TabChoosePort", "Choose a port");
        port.IsEnabled = canConnect;
        port.ItemsSource = vm.PortNames;
        // The tab can be ready before the first port scan finishes. Restore only
        // the configured value, and never overwrite an edit on a later refresh.
        var pendingPort = initialPort;
        void RestorePort()
        {
            if (pendingPort is null) return;
            var match = vm.PortNames.FirstOrDefault(name =>
                string.Equals(name, pendingPort, StringComparison.OrdinalIgnoreCase));
            if (match is not null) port.SelectedItem = match;
        }
        port.SelectionChanged += (_, _) => pendingPort = null;
        RestorePort();
        port.DropDownOpened += PortComboBox_DropDownOpened;
        var baud = TabSelector("TabBaud");
        baud.IsEnabled = vm.CanEditSerialParameters;
        baud.ItemsSource = vm.BaudRates;
        baud.SelectedItem = initialSerial.BaudRate;
        var mode = TabSelector("TabMode");
        mode.IsEnabled = vm.CanChangeTerminalMode;
        mode.ItemTemplate = (DataTemplate)Root.Resources["DisplayModeComboBoxItemTemplate"];
        AppToolTipService.SetToolTip(mode, UiText.Get("TabModeTip", "Terminal sends and receives text. HEX sends and displays exact bytes."));
        mode.ItemsSource = vm.RxDisplayModes;
        mode.SelectedItem = initialMode;
        form.Children.Add(ConnectionField(UiText.Get("TabPortLabel", "Port"), port));
        form.Children.Add(ConnectionField(UiText.Get("TabBaudLabel", "Baud rate"), baud));
        form.Children.Add(ConnectionField(UiText.Get("TabModeLabel", "RX / TX mode"), mode));
        var engine = AddSerialEngineField(form, initialEngine, canConnect);
        var format = new TabSerialFormat(initialSerial, baud.IsEnabled);
        form.Children.Add(format.Panel);
        var hint = CreateDialogHint(UiText.Get("TabModeReset", "Changing mode clears the log view and results. Saved logs are kept."));
        form.Children.Add(hint);
        var error = CreateDialogErrorText();
        form.Children.Add(error);
        if (vm.IsConnected)
            form.Children.Add(CreateDialogHint(UiText.Get("TabDisconnectFirst", "Disconnect to change the port or engine.")));

        CheckBox? arm = null;
        ComboBox? templates = null;
        var shared = group.Library.SharedModbusTemplate;
        var preview = new StackPanel { Name = "TabTemplatePreview", Spacing = 8, Visibility = Visibility.Collapsed };
        ModbusTemplate? draft = null;
        var modbusRevision = vm.Modbus?.SettingsRevision;
        var commandRevision = vm.Modbus?.CommandSettingsRevision;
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
            if (shared?.IsUsable() == true)
                templates.Items.Add(UiText.Get("SerialTabApplyTemplate", "Apply shared template"));
            templates.SelectedIndex = 0;
            templates.IsEnabled = !vm.IsModbusBusy && !vm.IsAutomationBusy;
            form.Children.Add(ConnectionField(UiText.Get("SerialTabModbus", "Modbus read groups and commands"), templates));
            AppToolTipService.SetToolTip(templates, templates.SelectedItem);
            preview.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Height > args.PreviousSize.Height)
                    preview.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            };
            form.Children.Add(preview);
        }

        var apply = UiText.Get("SerialTabApply", "Apply");
        var dialog = new ContentDialog
        {
            Title = $"{vm.TabLabel} · {UiText.Get("SerialTabSettingsLabel", "Tab settings")}",
            Content = new ScrollViewer { Content = form, MaxHeight = Math.Clamp(Root.XamlRoot.Size.Height - 220, 120, 520) },
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            PrimaryButtonText = canConnect ? UiText.Get("ActionConnect", "Connect") : apply,
            SecondaryButtonText = canConnect ? apply : "",
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            // Enter applies the draft. Connecting requires choosing Connect.
            DefaultButton = canConnect ? ContentDialogButton.Secondary : ContentDialogButton.Primary
        };

        void UpdateDraft()
        {
            hint.Visibility = mode.SelectedItem is RxDisplayMode value && value != initialMode
                ? Visibility.Visible : Visibility.Collapsed;
            var selected = SelectedTabPort(port);
            var issue = canConnect ? vm.PortSetupError(selected, false) : null;
            error.Text = issue ?? "";
            error.Visibility = issue is null ? Visibility.Collapsed : Visibility.Visible;
            var templateReady = templates?.SelectedIndex is not > 0 || draft is not null;
            dialog.IsPrimaryButtonEnabled = templateReady && (!canConnect || selected is not null && issue is null);
            dialog.IsSecondaryButtonEnabled = templateReady;
        }
        if (templates is not null)
            templates.SelectionChanged += (_, _) =>
            {
                AppToolTipService.SetToolTip(templates, templates.SelectedItem);
                var importing = templates.SelectedIndex == 2;
                draft = null;
                preview.Children.Clear();
                preview.Visibility = templates.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (templates.SelectedIndex > 0 && vm.Modbus is { } monitor)
                {
                    // Measure long names against the existing form, not the dialog's maximum width.
                    if (form.ActualWidth > 0) preview.MaxWidth = form.ActualWidth - form.Padding.Right;
                    ModbusTemplate? current;
                    try { current = monitor.CreateTabTemplate(); }
                    catch (ArgumentException) { current = null; }
                    draft = importing ? shared : current;
                    if (draft?.IsUsable() != true)
                    {
                        draft = null;
                        var message = CreateDialogErrorText();
                        message.Text = UiText.Get("TabTemplateInvalid", "Check the read settings and commands before copying.");
                        message.Visibility = Visibility.Visible;
                        preview.Children.Add(message);
                    }
                    else
                    {
                        var sections = TabModbusPreview.Build(draft, importing ? current : shared, importing,
                            monitor.PollingGroupsVisibility == Visibility.Collapsed ? 1 : monitor.PollingGroups.Count,
                            monitor.CommandChoices.Count);
                        foreach (var section in sections)
                            preview.Children.Add(new ContentPresenter
                            {
                                Content = section,
                                ContentTemplate = (DataTemplate)Root.Resources["TabModbusPreviewTemplate"],
                                HorizontalContentAlignment = HorizontalAlignment.Stretch
                            });
                    }
                }
                UpdateDraft();
            };
        port.SelectionChanged += (_, _) => UpdateDraft();
        mode.SelectionChanged += (_, _) => UpdateDraft();
        void OnStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(vm.SelectedPortAvailable)) RestorePort();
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
        var selectedPort = SelectedTabPort(port);
        var selectedSerial = format.Configuration with { BaudRate = selectedBaud };
        if (canConnect && result == ContentDialogResult.Primary &&
            (selectedPort is null || vm.PortSetupError(selectedPort, false) is not null))
        {
            vm.ReportDialogError(UiText.Get("TabCheckPort", "Check the selected port and try again."));
            return TabSetupAction.Cancel;
        }
        bool TemplateChanged() => templates?.SelectedIndex > 0 &&
            (draft is null || vm.IsModbusBusy || vm.IsAutomationBusy ||
             modbusRevision != vm.Modbus?.SettingsRevision || commandRevision != vm.Modbus?.CommandSettingsRevision ||
             !ReferenceEquals(shared, group.Library.SharedModbusTemplate));
        if (group.Revision != revision || group.SequenceWritePending || connection != vm.ConnectionRevision ||
            initialPort != vm.SelectedPort || initialMode != vm.SelectedRxDisplayMode || initialSerial != vm.SerialConfiguration ||
            initialEngine != vm.SelectedSerialEngine ||
            (canConnect && !vm.CanEditConnectionSettings) || (selectedMode != initialMode && !vm.CanChangeTerminalMode) ||
            (selectedSerial != initialSerial && !vm.CanEditSerialParameters) ||
            TemplateChanged())
        {
            vm.ReportDialogError(UiText.Get("TabSettingsChanged", "Settings changed. Reopen tab settings."));
            return TabSetupAction.Cancel;
        }
        if (!await vm.ApplyTabConfigurationAsync(selectedSerial)) return TabSetupAction.Cancel;
        if (IsClosingOrClosed || vm.IsShuttingDown || connection != vm.ConnectionRevision ||
            group.Revision != revision || group.SequenceWritePending || TemplateChanged()) return TabSetupAction.Cancel;
        if (templates?.SelectedIndex == 1) group.Library.SharedModbusTemplate = draft;
        if (templates?.SelectedIndex == 2 && !vm.ImportModbusTemplate(draft!)) return TabSetupAction.Cancel;
        // An empty selector while waiting for the scan is not a user edit.
        if (canConnect && (selectedPort is not null || pendingPort is null)) vm.SelectedPort = selectedPort;
        if (canConnect) vm.SelectedSerialEngine = SelectedEngine(engine);
        if (selectedMode != initialMode) vm.SelectedRxDisplayMode = selectedMode;
        if (arm is not null) vm.AutoTriggersArmed = vm.IsConnected && arm.IsChecked == true;
        return canConnect && result == ContentDialogResult.Primary ? TabSetupAction.Connect : TabSetupAction.Apply;
    }
}

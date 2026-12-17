using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using SerialMonitor.WinUI.Infrastructure;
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

    internal async Task ShowItemsAsync()
    {
        if (IsClosingOrClosed || _viewModel.SerialTab is not { } tab || _viewModel.TabGroup is not { } group) return;
        var revision = group.Revision;
        var form = new StackPanel { Spacing = 4, MinWidth = 360, Padding = new Thickness(0, 0, 12, 0) };
        void Hint(string text) => form.Children.Add(new TextBlock
        {
            Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap
        });
        Hint(UiText.Get("SerialTabScope", "Selections apply here. Edits to shared items affect all tabs."));

        static void Heading(StackPanel container, string title) => container.Children.Add(new TextBlock
        {
            Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2)
        });

        CheckBox Check(StackPanel container, string label, bool enabled)
        {
            var box = new CheckBox
            {
                Content = label, IsChecked = enabled,
                Style = (Style)Root.Resources["FormCheckBoxStyle"],
                ContentTemplate = (DataTemplate)Root.Resources[container == form ? "FormCheckBoxContentTemplate" : "TabOptionTemplate"]
            };
            AutomationProperties.SetName(box, label);
            if (container != form) AppToolTipService.SetToolTip(box, label);
            container.Children.Add(box);
            return box;
        }

        var library = group.Library;
        var columns = new Grid { ColumnSpacing = 12 };
        form.Children.Add(columns);
        StackPanel Column(string title)
        {
            var list = new StackPanel();
            Grid.SetColumn(list, columns.ColumnDefinitions.Count);
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            columns.Children.Add(list);
            Heading(list, title);
            return list;
        }
        var ruleList = Column(UiText.Get("SerialTabRules", "Rules"));
        var commandList = Column(UiText.Get("SerialTabCommands", "Quick commands"));
        var rules = library.LogRules.Select(rule => (rule.TabRuleId, Box: Check(ruleList, rule.Name,
            !tab.DisabledRules.Contains(rule.TabRuleId)))).ToList();
        var commands = library.SavedCommands.Select(c => (c.LibraryId,
            Box: Check(commandList, c.Name, !tab.HiddenCommands.Contains(c.LibraryId)))).ToList();
        Heading(form, UiText.Get("SerialTabSequences", "Sequences"));
        var sequences = library.CommandSequences.Select(s => (s.Name,
            Box: Check(form, s.Name, !tab.HiddenSequences.Contains(s.Name)))).ToList();
        var arm = Check(form, UiText.Get("SerialTabArm", "Allow rules on this port to send sequences automatically"),
            _viewModel.AutoTriggersArmed);
        arm.IsEnabled = _viewModel.IsConnected && sequences.Count > 0;
        Hint(sequences.Count == 0 ? UiText.Get("SerialTabNoSequences", "Add a sequence in Sequences to use automatic sending.")
            : !_viewModel.IsConnected ? UiText.Get("SerialTabConnectFirst", "Connect a port before allowing automatic sending.")
            : UiText.Get("SerialTabDisarm", "Disconnecting or editing shared rules or sequences disables automatic sending."));
        var templateHeading = UiText.Get("SerialTabModbus", "Modbus read groups and commands");
        Heading(form, templateHeading);
        var templates = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["CompactComboBoxStyle"]
        };
        AutomationProperties.SetName(templates, templateHeading);
        templates.Items.Add(UiText.Get("SerialTabKeep", "Keep current settings"));
        templates.Items.Add(UiText.Get("SerialTabSaveTemplate", "Save this tab as the shared template"));
        if (library.SharedModbusTemplate is not null)
            templates.Items.Add(UiText.Get("SerialTabApplyTemplate", "Replace this tab’s settings with the shared template"));
        templates.SelectedIndex = 0;
        templates.IsEnabled = !_viewModel.IsModbusBusy;
        form.Children.Add(templates);
        var dialog = new ContentDialog
        {
            Title = $"{_viewModel.TabLabel} · {UiText.Get("SerialTabSettingsLabel", "Tab settings")}",
            Content = new ScrollViewer { Content = form, MaxHeight = Math.Clamp(Root.XamlRoot.Size.Height - 240, 160, 540) },
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            PrimaryButtonText = UiText.Get("SerialTabApply", "Apply"), CloseButtonText = UiText.Get("DialogCancel", "Cancel")
        };
        var port = _viewModel.TabPort;
        var connectionRevision = _viewModel.ConnectionRevision;
        if (await ShowWindowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (group.Revision != revision || group.SequenceWritePending || port != _viewModel.TabPort ||
            connectionRevision != _viewModel.ConnectionRevision || _viewModel.IsShuttingDown)
        {
            _viewModel.ReportDialogError("목록이나 포트가 변경되었습니다. 탭 설정을 다시 열어 주세요.");
            return;
        }
        tab.DisabledRules = rules.Where(r => r.Box.IsChecked != true).Select(r => r.TabRuleId).ToHashSet();
        tab.HiddenSequences = sequences.Where(s => s.Box.IsChecked != true).Select(s => s.Name).ToHashSet();
        tab.HiddenCommands = commands.Where(c => c.Box.IsChecked != true).Select(c => c.LibraryId).ToHashSet();
        group.SelectItems(_viewModel);
        _viewModel.AutoTriggersArmed = _viewModel.IsConnected && arm.IsEnabled && arm.IsChecked == true;
        if (templates.SelectedIndex == 1) library.SharedModbusTemplate = _viewModel.ExportModbusTemplate();
        if (templates.SelectedIndex == 2 && library.SharedModbusTemplate is { } template)
            _viewModel.ImportModbusTemplate(template);
    }
}

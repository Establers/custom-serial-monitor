using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    internal Action RefreshHeader { get; set; } = () => { };
    internal Action ReleaseHeader { get; set; } = () => { };
    internal uint NotificationId => _trayNotifier.IconId;
    internal Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) => ShowWindowDialogAsync(dialog);
    private async void TabItemsButton_Click(object sender, RoutedEventArgs args) => await ShowItemsAsync();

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
        var form = new StackPanel { Spacing = 4, MinWidth = 320 };
        form.Children.Add(new TextBlock
        {
            Text = "사용 여부는 이 탭에만 적용하고, 내용은 모든 탭이 공유합니다.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap
        });
        void Heading(string text) => form.Children.Add(new TextBlock
        {
            Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0)
        });
        CheckBox Check(string label, bool enabled)
        {
            var box = new CheckBox { Content = label, IsChecked = enabled };
            form.Children.Add(box);
            return box;
        }

        var library = group.Library;
        Heading("룰");
        var rules = library.LogRules.Select(rule => (rule.TabRuleId, Box: Check(rule.Name,
            !tab.DisabledRules.Contains(rule.TabRuleId)))).ToList();
        Heading("빠른 명령");
        var commands = library.SavedCommands.Select(c => (c.LibraryId,
            Box: Check(c.Name, !tab.HiddenCommands.Contains(c.LibraryId)))).ToList();
        Heading("시퀀스");
        var sequences = library.CommandSequences.Select(s => (s.Name,
            Box: Check(s.Name, !tab.HiddenSequences.Contains(s.Name)))).ToList();
        var arm = Check("이 포트에서 룰 감지 시 시퀀스 자동 송신 허용", _viewModel.AutoTriggersArmed);
        arm.IsEnabled = _viewModel.IsConnected;
        form.Children.Add(new TextBlock
        {
            Text = "연결이 끊기거나 공통 룰·시퀀스가 바뀌면 자동 송신이 꺼집니다.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap
        });
        Heading("Modbus 읽기 그룹과 명령");
        var templates = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        templates.Items.Add("변경 안 함");
        templates.Items.Add("현재 구성을 공통 템플릿으로 저장");
        if (library.SharedModbusTemplate is not null)
            templates.Items.Add("이 탭의 구성을 공통 템플릿으로 교체");
        templates.SelectedIndex = 0;
        templates.IsEnabled = !_viewModel.IsModbusBusy;
        form.Children.Add(templates);
        var dialog = new ContentDialog
        {
            Title = $"{_viewModel.TabLabel} · 탭 설정",
            Content = new ScrollViewer { Content = form, MaxHeight = Math.Clamp(Root.XamlRoot.Size.Height - 240, 160, 540) },
            XamlRoot = Root.XamlRoot, PrimaryButtonText = "적용", CloseButtonText = "취소"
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

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI.Views;

public sealed partial class PluginGuideView : UserControl
{
    private readonly PluginGuideViewModel _model = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _feedbackTimer;

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _activityTimer;

    public PluginGuideView()
    {
        InitializeComponent();
        GuideRoot.DataContext = _model;
        _activityTimer = DispatcherQueue.CreateTimer();
        _activityTimer.Interval = TimeSpan.FromMilliseconds(500);
        _activityTimer.Tick += (_, _) => RefreshControl();
        Loaded += (_, _) =>
        {
            if (DataContext is MainViewModel main)
            {
                ControlPanel.DataContext = main.PluginControl;
                RefreshControl();
                _activityTimer.Start();
            }
            _model.RefreshInspection();
        };
        Unloaded += (_, _) =>
        {
            _feedbackTimer?.Stop();
            _activityTimer.Stop();
            _model.StopInspection();
        };
    }

    private void RefreshControl()
    {
        if (_model.SelectedPageIndex == 4 && DataContext is MainViewModel main)
            main.RefreshPluginControl();
    }

    private void ShowControl_Click(object sender, RoutedEventArgs args) => _model.SelectedPageIndex = 4;

    private void Describe_Click(object sender, RoutedEventArgs args)
    {
        _model.CheckCompatibility();
    }

    private void CopySnippet_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string text }) return;
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            _model.ActionStatus = sender is Button { DataContext: PluginControlViewModel }
                ? "인스턴스 ID를 복사했습니다." : "복사했습니다. AI 도구나 설정 파일에 붙여넣으세요.";
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("PluginGuide.Copy", ex);
            _model.ActionStatus = "복사 실패 · 본문을 선택하고 Ctrl+C를 누르세요.";
        }
        ShowFeedback();
    }

    private async void OpenMemory_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            var memory = new AgentMemoryStore();
            await memory.InitializeAsync();
            Process.Start(new ProcessStartInfo { FileName = memory.DirectoryPath, UseShellExecute = true });
            _model.ActionStatus = UiText.Get("AgentMemoryOpened", "메모리 폴더를 열었습니다.");
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("PluginGuide.OpenMemory", ex);
            _model.ActionStatus = UiText.Get("AgentMemoryOpenFailed", "메모리 폴더를 열지 못했습니다. 표시된 경로와 폴더 권한을 확인하세요.");
        }
        finally { button.IsEnabled = true; }
        ShowFeedback();
    }

    private void ShowFeedback()
    {
        CopyFeedback.Visibility = Visibility.Visible;
        if (_feedbackTimer is null)
        {
            _feedbackTimer = DispatcherQueue.CreateTimer();
            _feedbackTimer.Interval = TimeSpan.FromSeconds(4);
            _feedbackTimer.IsRepeating = false;
            _feedbackTimer.Tick += (_, _) => CopyFeedback.Visibility = Visibility.Collapsed;
        }
        _feedbackTimer.Stop();
        _feedbackTimer.Start();
    }

    private void FindTool_Click(object sender, RoutedEventArgs args) => _model.RefreshToolPath();

    private void Page_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        ArticleScroll?.ChangeView(null, 0, null, true);
        if (CopyFeedback is not null) CopyFeedback.Visibility = Visibility.Collapsed;
    }

    private void Client_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(sender, LinuxClientPicker) && LinuxSkillStatus is not null) LinuxSkillStatus.Text = "";
        if (CopyFeedback is not null) CopyFeedback.Visibility = Visibility.Collapsed;
    }

    private void Guide_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 680;
        var stacked = args.NewSize.Width < 600;
        var narrow = args.NewSize.Width < 410;
        Grid.SetColumn(OpenLinuxGuide, narrow ? 0 : 2);
        Grid.SetColumnSpan(OpenLinuxGuide, narrow ? 4 : 1);
        Grid.SetRow(OpenLinuxGuide, narrow ? 1 : 0);
        Grid.SetColumn(EditorShareStatus, stacked ? 0 : 3);
        Grid.SetColumnSpan(EditorShareStatus, stacked ? 4 : 1);
        Grid.SetRow(EditorShareStatus, narrow ? 2 : stacked ? 1 : 0);
        NavigationColumn.Width = new GridLength(compact ? 0 : 140);
        WideNavigation.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactNavigation.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        var stackFields = args.NewSize.Width < 800;
        ClientColumn.Width = stackFields ? new GridLength(1, GridUnitType.Star) : new GridLength(200);
        Grid.SetColumnSpan(ClientField, stackFields ? 2 : 1);
        Grid.SetColumn(ToolPathField, stackFields ? 0 : 1);
        Grid.SetRow(ToolPathField, stackFields ? 1 : 0);
        Grid.SetColumnSpan(ToolPathField, stackFields ? 2 : 1);
    }
}

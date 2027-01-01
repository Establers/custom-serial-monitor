using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SerialMonitor.WinUI.Views;

public sealed partial class PluginGuideView : UserControl
{
    private readonly PluginGuideViewModel _model = new();
    private DispatcherQueueTimer? _feedbackTimer;
    private DispatcherQueueTimer? _activityTimer;

    public PluginGuideView()
    {
        InitializeComponent();
        GuideRoot.DataContext = _model;
        Loaded += (_, _) =>
        {
            if (_shuttingDown) return;
            if (DataContext is MainViewModel main)
            {
                ControlPanel.DataContext = main.PluginControl;
                RefreshControl();
                if (_activityTimer is null)
                {
                    _activityTimer = DispatcherQueue.CreateTimer();
                    _activityTimer.Interval = TimeSpan.FromMilliseconds(500);
                    _activityTimer.Tick += ActivityTick;
                }
                _activityTimer.Start();
            }
            _model.RefreshInspection();
        };
        Unloaded += (_, _) =>
        {
            StopDisplayTimers();
            ControlPanel.DataContext = null;
            _model.StopInspection();
        };
    }

    // The dispatcher retains a subscribed Tick handler even for a stopped
    // timer. A guide that was never opened will never receive Unloaded.
    internal void StopDisplayTimers()
    {
        if (_activityTimer is { } activity)
        {
            _activityTimer = null;
            activity.Stop();
            activity.Tick -= ActivityTick;
        }
        if (_feedbackTimer is { } feedback)
        {
            _feedbackTimer = null;
            feedback.Stop();
            feedback.Tick -= FeedbackTick;
            CopyFeedback.Visibility = Visibility.Collapsed;
        }
    }

    private void ActivityTick(DispatcherQueueTimer sender, object args)
    {
        if (ReferenceEquals(sender, _activityTimer)) RefreshControl();
    }

    private void FeedbackTick(DispatcherQueueTimer sender, object args)
    {
        if (ReferenceEquals(sender, _feedbackTimer)) CopyFeedback.Visibility = Visibility.Collapsed;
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
                ? "인스턴스 ID를 복사했습니다." : UiText.Get("SshAgentCopied", "Copied");
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("PluginGuide.Copy", ex);
            _model.ActionStatus = "복사 실패 · 본문을 선택하고 Ctrl+C를 누르세요.";
        }
        ShowFeedback();
    }

    private async void OpenProjectNotes_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            var path = await _model.PrepareProjectNotesAsync();
            if (_shuttingDown || !IsLoaded) return;
            if (!await Windows.System.Launcher.LaunchFolderPathAsync(path))
                throw new IOException("Explorer could not open the project notes folder.");
            _model.ActionStatus = UiText.Get("ProjectNotesOpened", "프로젝트 노트 폴더를 열었습니다.");
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("PluginGuide.OpenProjectNotes", ex);
            _model.ActionStatus = UiText.Get("ProjectNotesOpenFailed", "프로젝트 노트 폴더를 열지 못했습니다. 경로와 폴더 권한을 확인하세요.");
        }
        finally { button.IsEnabled = true; }
        ShowFeedback();
    }

    private void ShowFeedback()
    {
        if (_shuttingDown || !IsLoaded) return;
        CopyFeedback.Visibility = Visibility.Visible;
        if (_feedbackTimer is null)
        {
            _feedbackTimer = DispatcherQueue.CreateTimer();
            _feedbackTimer.Interval = TimeSpan.FromSeconds(4);
            _feedbackTimer.IsRepeating = false;
            _feedbackTimer.Tick += FeedbackTick;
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

    private void ShareBar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // The navigation column reduces the width available for the port and account.
        var buttonsWidth = ShareActions.ActualWidth + OpenLinuxGuide.ActualWidth + EditorShareBar.ColumnSpacing * 2;
        var narrow = EditorShareBar.ActualWidth < buttonsWidth;
        var stacked = EditorShareBar.ActualWidth < buttonsWidth + 290;
        Grid.SetColumn(OpenLinuxGuide, narrow ? 0 : 2);
        Grid.SetColumnSpan(OpenLinuxGuide, narrow ? 3 : 1);
        Grid.SetRow(OpenLinuxGuide, narrow ? 1 : 0);
        OpenLinuxGuide.Margin = narrow ? new Thickness(0, 4, 0, 0) : default;
        Grid.SetColumn(EditorShareStatus, stacked ? 0 : 1);
        Grid.SetColumnSpan(EditorShareStatus, stacked ? 3 : 1);
        Grid.SetRow(EditorShareStatus, narrow ? 2 : stacked ? 1 : 0);
        EditorShareStatus.Margin = stacked ? new Thickness(0, 3, 0, 0) : default;
    }

    private void Guide_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < 680;
        NavigationColumn.Width = new GridLength(compact ? 0 : 140);
        WideNavigation.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactNavigation.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        var stackFields = args.NewSize.Width < 800;
        ClientColumn.Width = stackFields ? new GridLength(1, GridUnitType.Star) : new GridLength(250);
        Grid.SetColumnSpan(ClientField, stackFields ? 2 : 1);
        Grid.SetColumn(ToolPathField, stackFields ? 0 : 1);
        Grid.SetRow(ToolPathField, stackFields ? 1 : 0);
        Grid.SetColumnSpan(ToolPathField, stackFields ? 2 : 1);
    }
}

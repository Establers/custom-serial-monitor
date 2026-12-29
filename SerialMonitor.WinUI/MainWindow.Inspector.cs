using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private void InitializeInspectorForms()
    {
        SettingsForm.DefineSections(
            (InspectorSection.Connection, SerialBehaviorPage, SerialBehaviorHeading),
            (InspectorSection.ControlLines, SerialLinesPage, SerialLinesHeading),
            (InspectorSection.Appearance, AppearancePage, AppearanceHeading),
            (InspectorSection.Terminal, TerminalPage, TerminalHeading),
            (InspectorSection.Profile, ProfilePage, ProfileHeading));
        LogForm.DefineSections(
            (InspectorSection.LogCapture, LogCapturePage, LogCaptureHeading),
            (InspectorSection.LogDestination, LogDestinationPage, LogDestinationHeading),
            (InspectorSection.LogRotation, LogRotationPage, LogRotationHeading));
    }

    private void HelpView_Navigate(HelpTab target, InspectorSection? section)
    {
        if (IsClosingOrClosed) return;
        InspectorTabView.SelectedItem = target switch
        {
            HelpTab.Events => EventsTabViewItem,
            HelpTab.Protocol => ProtocolTabViewItem,
            HelpTab.Search => SearchTabViewItem,
            HelpTab.Sequences => SequencesTabViewItem,
            HelpTab.Rules => RulesTabViewItem,
            HelpTab.Bridge => BridgeTabViewItem,
            HelpTab.Log => LogTabViewItem,
            HelpTab.Settings => SettingsTabViewItem,
            HelpTab.Plugin => PluginTabViewItem,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        if (section.HasValue && InspectorTabView.SelectedItem is TabViewItem { Content: Views.InspectorFormView form })
            form.ShowSection(section.Value);
    }

    private void ShowLogDestination_Click(object sender, RoutedEventArgs args)
    {
        if (!IsClosingOrClosed) LogForm.ShowSection(InspectorSection.LogDestination);
    }

    private async void RestoreLogDirectory_Click(object sender, RoutedEventArgs args)
    {
        if (IsClosingOrClosed) return;
        await _viewModel.SetLogSaveDirectoryAsync(_viewModel.LogSaveDirectory);
    }

    private bool _inspectorRevealQueued;

    private void InspectorTabView_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (IsClosingOrClosed || _inspectorRevealQueued || args.NewSize.Width <= 0 || args.NewSize.Width >= args.PreviousSize.Width) return;
        // The tab strip updates its scroll extent after the resize, including a move to a side dock.
        _inspectorRevealQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _inspectorRevealQueued = false;
            if (!IsClosingOrClosed && InspectorTabView.SelectedItem is TabViewItem { IsLoaded: true } item)
                item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    // The inspector can be narrow even when the window is maximized.
    private void InspectorToolbar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid { Children.Count: 2 } toolbar || args.NewSize.Width <= 0) return;
        var actions = (FrameworkElement)toolbar.Children[1];
        var stacked = args.NewSize.Width < 520;
        if (stacked == (Grid.GetRow(actions) == 1)) return;

        Grid.SetRow(actions, stacked ? 1 : 0);
        Grid.SetColumn(actions, stacked ? 0 : 1);
        Grid.SetColumnSpan(actions, stacked ? 2 : 1);
        toolbar.RowSpacing = stacked ? 4 : 0;
    }

    private bool _isInspectorCollapsed;
    private bool _isInspectorResizeDragging;
    private bool _inspectorResizeMoved;
    private double _inspectorResizeStartX;
    private double _inspectorResizeStartY;
    private double _inspectorResizeStartHeight;
    private double _pendingInspectorResizeHeight;
    private double _liveInspectorResizeHeight = double.NaN;
    private double _lastExpandedInspectorHeight = double.NaN;
    private long _lastInspectorClickTimestamp;
    private uint _lastInspectorClickPointerId;
    private double _lastInspectorClickX;
    private double _lastInspectorClickY;
    private uint? _activeInspectorResizePointerId;

    private const double InspectorCollapseThreshold = 56;
    private const double InspectorDragThreshold = 3;
    private const double InspectorDoubleClickDistance = 8;

    private void InspectorResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsClosingOrClosed || !CanShowInspector) return;
        var point = args.GetCurrentPoint(MainContentGrid);
        if (_activeDockPointerId is not null || _isInspectorResizeDragging ||
            !point.Properties.IsLeftButtonPressed ||
            sender is not UIElement handle)
        {
            return;
        }

        _inspectorResizeMoved = false;
        _inspectorResizeStartX = point.Position.X;
        _inspectorResizeStartY = point.Position.Y;
        _inspectorResizeStartHeight = _isInspectorCollapsed
            ? 0
            : InspectorExtent;
        _pendingInspectorResizeHeight = _inspectorResizeStartHeight;
        _liveInspectorResizeHeight = double.NaN;

        if (!_isInspectorCollapsed && _inspectorResizeStartHeight > InspectorCollapseThreshold)
        {
            RememberInspectorExtent(_inspectorResizeStartHeight);
        }

        InspectorPanel.MinHeight = 0;
        if (!handle.CapturePointer(args.Pointer))
        {
            _isInspectorResizeDragging = false;
            _inspectorResizeMoved = false;
            _liveInspectorResizeHeight = double.NaN;
            _activeInspectorResizePointerId = null;
            ResetInspectorClickTracking();
            return;
        }

        _activeInspectorResizePointerId = args.Pointer.PointerId;
        _isInspectorResizeDragging = true;
        args.Handled = true;
    }

    private void InspectorResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_isInspectorResizeDragging ||
            _activeInspectorResizePointerId != args.Pointer.PointerId)
        {
            return;
        }

        var point = args.GetCurrentPoint(MainContentGrid);
        if (!point.Properties.IsLeftButtonPressed)
        {
            ResetInspectorClickTracking();
            FinishInspectorResize(sender as UIElement, releasePointerCapture: true);
            return;
        }

        UpdateInspectorResize(point.Position.X, point.Position.Y);
        args.Handled = true;
    }

    private void UpdateInspectorResize(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        _inspectorResizeMoved |= InspectorResizeInteractionPolicy.HasMoved(
            _inspectorResizeStartX, _inspectorResizeStartY, x, y, InspectorDragThreshold);
        if (!_inspectorResizeMoved) return;

        var inspectorHeight = InspectorDockLayout.ResizeExtent(
            _inspectorDockPosition, _inspectorResizeStartHeight,
            x - _inspectorResizeStartX, y - _inspectorResizeStartY,
            MaximumInspectorExtent(_inspectorDockPosition));
        // Capture keeps delivering moves outside the window. Once clamped,
        // further movement past the same edge needs no layout work.
        if (inspectorHeight == _pendingInspectorResizeHeight) return;
        _pendingInspectorResizeHeight = inspectorHeight;
        ApplyInspectorResize(inspectorHeight, persistExpandedHeight: false);
    }

    private void InspectorResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_isInspectorResizeDragging ||
            _activeInspectorResizePointerId != args.Pointer.PointerId)
        {
            return;
        }

        var point = args.GetCurrentPoint(MainContentGrid);
        var pointerId = args.Pointer.PointerId;
        var wasClick = !_inspectorResizeMoved &&
            Math.Abs(point.Position.X - _inspectorResizeStartX) <= InspectorDragThreshold &&
            Math.Abs(point.Position.Y - _inspectorResizeStartY) <= InspectorDragThreshold;

        FinishInspectorResize(sender as UIElement, releasePointerCapture: true);
        if (wasClick)
        {
            RegisterInspectorHandleClick(pointerId, point.Position.X, point.Position.Y);
        }
        else
        {
            ResetInspectorClickTracking();
        }

        args.Handled = true;
    }

    private void InspectorResizeHandle_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (!_isInspectorResizeDragging ||
            _activeInspectorResizePointerId != args.Pointer.PointerId)
        {
            return;
        }

        ResetInspectorClickTracking();
        FinishInspectorResize(sender as UIElement, releasePointerCapture: false);
    }

    private void RegisterInspectorHandleClick(uint pointerId, double x, double y)
    {
        var clickTimestamp = Stopwatch.GetTimestamp();
        var isDoubleClick = _lastInspectorClickTimestamp != 0 &&
            InspectorResizeInteractionPolicy.IsDoubleClick(
                Stopwatch.GetElapsedTime(_lastInspectorClickTimestamp, clickTimestamp),
                TimeSpan.FromMilliseconds(GetDoubleClickTime()),
                _lastInspectorClickPointerId,
                pointerId,
                _lastInspectorClickX,
                _lastInspectorClickY,
                x,
                y,
                InspectorDoubleClickDistance);

        if (isDoubleClick)
        {
            ResetInspectorClickTracking();
            ToggleInspectorCollapsed();
            return;
        }

        _lastInspectorClickTimestamp = clickTimestamp;
        _lastInspectorClickPointerId = pointerId;
        _lastInspectorClickX = x;
        _lastInspectorClickY = y;
    }

    private void ResetInspectorClickTracking()
    {
        _lastInspectorClickTimestamp = 0;
        _lastInspectorClickPointerId = 0;
        _lastInspectorClickX = 0;
        _lastInspectorClickY = 0;
    }

    private void FinishInspectorResize(UIElement? handle, bool releasePointerCapture)
    {
        if (!_isInspectorResizeDragging)
        {
            return;
        }

        var shouldCommitResize = _inspectorResizeMoved;
        _isInspectorResizeDragging = false;
        _inspectorResizeMoved = false;
        _activeInspectorResizePointerId = null;
        if (releasePointerCapture)
        {
            handle?.ReleasePointerCaptures();
        }

        if (shouldCommitResize)
        {
            CommitInspectorResize(_pendingInspectorResizeHeight);
        }
        else
        {
            _liveInspectorResizeHeight = double.NaN;
            QueueXtermFit();
        }
    }

    private void InterruptInspectorInteraction()
    {
        CancelInspectorDockDrag();
        ResetInspectorClickTracking();
        // Window activation/geometry can change before CaptureLost is delivered.
        // Clear the gesture before releasing capture so reentrant events are inert.
        FinishInspectorResize(InspectorResizeHandle, releasePointerCapture: true);
    }

    private void ApplyInspectorResize(double inspectorHeight, bool persistExpandedHeight)
    {
        var wasCollapsed = _isInspectorCollapsed;
        _isInspectorCollapsed = inspectorHeight <= InspectorCollapseThreshold;
        _liveInspectorResizeHeight = persistExpandedHeight
            ? double.NaN
            : inspectorHeight;
        if (persistExpandedHeight && !_isInspectorCollapsed)
        {
            RememberInspectorExtent(inspectorHeight);
        }

        // A move is already clamped to this dock. Reapply the full layout only
        // on collapse/restore or commit, not for every pixel of the drag.
        if (persistExpandedHeight || wasCollapsed != _isInspectorCollapsed)
        {
            ApplyInspectorLayout();
            return;
        }
        if (_isInspectorCollapsed || IsClosingOrClosed || _splitMode) return;

        var extent = new GridLength(inspectorHeight);
        switch (_inspectorDockPosition)
        {
            case InspectorDockPosition.Bottom: ContentInspectorRow.Height = extent; break;
            case InspectorDockPosition.Left: LogColumn.Width = extent; break;
            case InspectorDockPosition.Right: InspectorColumn.Width = extent; break;
        }
    }

    private void InspectorResizeHandle_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!AppShortcuts.Matches(AppShortcutAction.ListActivate, args.Key)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown && !_isInspectorResizeDragging) ToggleInspectorCollapsed();
    }

    internal bool IsInspectorVisible => InspectorPanel.Visibility == Visibility.Visible;

    internal void ToggleInspectorCollapsed()
    {
        if (IsClosingOrClosed || _splitMode || !CanShowInspector) return;
        _liveInspectorResizeHeight = double.NaN;
        if (!_isInspectorCollapsed && InspectorExtent > InspectorCollapseThreshold)
        {
            RememberInspectorExtent(InspectorExtent);
        }

        _isInspectorCollapsed = !_isInspectorCollapsed;
        ApplyInspectorLayout();
        QueueXtermFit();
        QueueInspectorLayoutSave();
    }

    private void CommitInspectorResize(double inspectorHeight)
    {
        ApplyInspectorResize(inspectorHeight, persistExpandedHeight: true);
        QueueInspectorLayoutSave();
        QueueXtermFit();
    }
}

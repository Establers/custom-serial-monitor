using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;
using Workspace = SerialMonitor.WinUI.Infrastructure.TabWorkspace<SerialMonitor.WinUI.IConnectionTab>;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private sealed record Gesture(Pointer Pointer, Point Start, IConnectionTab? Tab, Workspace.Split? Split,
        double Initial, bool WasOpen, double SavedToolsHeight = 0)
    {
        public bool Moved { get; set; }
        public ResizeHandleControl? Grip { get; init; }
    }

    private sealed record DropTarget(IConnectionTab Tab, TabDrop Side, int Index, PaneBounds Bounds);
    private DropTarget? _dropTarget;
    private readonly Grid _preview = (Grid)((DataTemplate)Application.Current.Resources["TabDropPreviewTemplate"]).LoadContent();
    private readonly Storyboard _previewFade = new();
    private readonly Windows.UI.ViewManagement.UISettings _motionSettings = new();
    private Gesture? _gesture;
    private long _lastClick;
    private FrameworkElement? _clickedItem;
    private Point _lastPosition;
    private uint _lastPointer;

    private void InitializeGestures()
    {
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(130),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, _preview);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _previewFade.Children.Add(fade);
        Grid.SetRowSpan(_preview, 2);
        _layout.Children.Add(_preview);
        _layout.PointerMoved += OnWorkspaceMove;
        _layout.PointerReleased += OnWorkspaceRelease;
        _layout.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer.PointerId == _gesture?.Pointer.PointerId) EndGesture(true);
        };
        _layout.PointerCanceled += (_, _) => EndGesture(true);
    }

    private Action BindGroupInput(IConnectionTab view, TabViewItem item)
    {
        void Activate()
        {
            if (!_building && !Blocked && _gesture is null && view.Page.Visibility == Visibility.Visible)
                Select(view);
        }
        void Pressed(object sender, PointerRoutedEventArgs args)
        {
            if (Blocked || _gesture is not null) return;
            var point = args.GetCurrentPoint(_pages);
            if (!point.Properties.IsLeftButtonPressed) return;
            // The close button retains its native click and automation behavior.
            for (var node = args.OriginalSource as DependencyObject; node is not null && node != item;
                 node = VisualTreeHelper.GetParent(node))
                if (node is ButtonBase) return;
            if (!_layout.CapturePointer(args.Pointer)) return;
            _gesture = new(args.Pointer, point.Position, view, null, 0, false);
            args.Handled = true;
        }
        PointerEventHandler pointer = (_, _) => Activate();
        // GettingFocus is read-only: switching groups here can collapse the
        // element losing focus. By GotFocus, WinUI may have promoted a
        // programmatic request to Pointer or Keyboard, so keep the original intent.
        DependencyObject? requested = null;
        void RequestingFocus(UIElement sender, GettingFocusEventArgs args)
        {
            requested = args.FocusState is FocusState.Pointer or FocusState.Keyboard
                ? args.NewFocusedElement : null;
        }
        void Focused(object sender, RoutedEventArgs args)
        {
            if (requested is null || !ReferenceEquals(requested, args.OriginalSource)) return;
            requested = null;
            if (view.Page.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), args.OriginalSource))
                Activate();
        }
        // Handle the bubbling press before TabViewItem starts tracking a native drag.
        // The workspace captures the pointer, so the item won't receive the release.
        UIElement? surface = null;
        PointerEventHandler pressed = Pressed;
        void BindSurface(object sender, RoutedEventArgs args)
        {
            surface?.RemoveHandler(UIElement.PointerPressedEvent, pressed);
            surface = VisualTreeHelper.GetChildrenCount(item) > 0
                ? VisualTreeHelper.GetChild(item, 0) as UIElement : null;
            surface?.AddHandler(UIElement.PointerPressedEvent, pressed, true);
        }
        item.Loaded += BindSurface;
        view.Page.AddHandler(UIElement.PointerPressedEvent, pointer, true);
        view.Page.GettingFocus += RequestingFocus;
        view.Page.GotFocus += Focused;
        return () =>
        {
            if (_clickedItem == item) _clickedItem = null;
            if (_gesture?.Tab == view) EndGesture(true);
            item.Loaded -= BindSurface;
            surface?.RemoveHandler(UIElement.PointerPressedEvent, pressed);
            view.Page.RemoveHandler(UIElement.PointerPressedEvent, pointer);
            view.Page.GettingFocus -= RequestingFocus;
            view.Page.GotFocus -= Focused;
        };
    }

    private void SyncDividers()
    {
        var splits = _workspace.Dividers.ToArray();
        while (_dividers.Count > splits.Length)
        {
            _pages.Children.Remove(_dividers[^1]);
            _dividers.RemoveAt(_dividers.Count - 1);
        }
        for (var i = 0; i < splits.Length; i++)
        {
            if (i == _dividers.Count)
            {
                var grip = new ResizeHandleControl();
                ConfigureGrip(grip);
                // Parent splits come first and own the crossing between handles.
                Canvas.SetZIndex(grip, Workspace.Limit + 1 - i);
                _pages.Children.Add(grip);
                _dividers.Add(grip);
            }
            _dividers[i].Tag = splits[i];
            SetGripDirection(_dividers[i], splits[i].Stacked);
        }
    }

    private static void SetGripDirection(ResizeHandleControl grip, bool stacked)
    {
        grip.SetHorizontal(!stacked);
        const double inset = Workspace.Divider / 2;
        var target = (Border)grip.Content;
        target.Padding = stacked ? new Thickness(0, inset - 1, 0, inset) : new Thickness(inset - 1, 0, inset, 0);
        var line = (Border)target.Child;
        ((Border)line.Child).Margin = stacked ? new Thickness(0, -1, 0, -1) : new Thickness(-1, 0, -1, 0);
    }

    private void ConfigureGrip(ResizeHandleControl grip)
    {
        var tools = grip == _toolsHandle;
        grip.IsTabStop = true;
        grip.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        grip.VerticalContentAlignment = VerticalAlignment.Stretch;
        var highlight = new Border { Style = (Style)Application.Current.Resources["WorkbenchAccentStyle"], Opacity = 0 };
        // ContentControl's default template only hit-tests the presenter, not its padding.
        grip.Content = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new Border { Child = highlight, Style = (Style)Application.Current.Resources["WorkbenchDividerStyle"] }
        };
        if (tools) SetGripDirection(grip, stacked: true);
        AutomationProperties.SetName(grip, tools ? UiText.Get("GroupToolGrip", "Drag to resize tools or double-click to toggle") :
            UiText.Get("GroupGrip", "Resize groups with the mouse or arrow keys"));
        grip.PointerEntered += (_, _) => highlight.Opacity = .9;
        grip.PointerExited += (_, _) => { if (_gesture?.Grip != grip) highlight.Opacity = 0; };
        grip.PointerPressed += (_, e) =>
        {
            if (Blocked || _gesture is not null) return;
            var point = e.GetCurrentPoint(_pages);
            if (!point.Properties.IsLeftButtonPressed || !_layout.CapturePointer(e.Pointer)) return;
            var s = grip.Tag as Workspace.Split;
            _gesture = new(e.Pointer, point.Position, null, s, s?.VisibleFraction ?? _tools.ActualHeight,
                _toolsOpen, _toolsHeight) { Grip = grip };
            highlight.Opacity = 1;
            e.Handled = true;
        };
        grip.KeyDown += (_, e) =>
        {
            if (Blocked) return;
            if (tools && AppShortcuts.Matches(AppShortcutAction.ListActivate, e.Key))
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown) ToggleTools();
                return;
            }
            var split = grip.Tag as Workspace.Split;
            var delta = AppShortcuts.Matches(AppShortcutAction.DividerBack, e.Key) ? -1 :
                AppShortcuts.Matches(AppShortcutAction.DividerForward, e.Key) ? 1 : 0;
            if (delta == 0) return;
            e.Handled = true;
            if (split is not null)
            {
                if (!e.KeyStatus.WasKeyDown) _workspace.Remember();
                split.Resize(split.VisibleFraction + delta * .04);
                ArrangeWorkspace();
            }
            else ResizeTools(_tools.ActualHeight - delta * 30);
        };
    }

    private void ResizeTools(double height)
    {
        var open = height > 40;
        if (open) _toolsHeight = Math.Clamp(height, 80, Math.Max(80, _layout.ActualHeight * .48));
        if (open != _toolsOpen) ToggleTools();
        else SizeTools();
    }

    private DropTarget? HitTest(IConnectionTab tab, Point point)
    {
        foreach (var bar in _bars)
        {
            if (bar.Pane is not { } pane || !pane.Bounds.Contains(point.X, point.Y)) continue;
            var bounds = pane.Bounds;
            var header = bounds.Y == 0 ? _sharedHeader ?? bar : bar;
            var h = header.Row.ActualHeight;
            if (point.Y < bounds.Y + h)
            {
                if (header.Compact.Visibility == Visibility.Visible) return null;
                if (point.X >= bounds.X + bar.Strip.ActualWidth) return null;
                var index = 0;
                var x = bounds.X;
                foreach (var peer in pane.Tabs)
                {
                    var item = _items[peer];
                    var left = item.TransformToVisual(_pages).TransformPoint(default).X;
                    x = left;
                    if (point.X < left + item.ActualWidth / 2) break;
                    index++;
                    x += item.ActualWidth;
                }
                var old = pane.Tabs.IndexOf(tab);
                if (old >= 0 && (index == old || index == old + 1)) return null;
                // Snap the origin before placing the two-DIP marker. At 150% DPI
                // rounding both half-pixel edges separately can turn 3 pixels into 4.
                var scale = bar.Row.XamlRoot.RasterizationScale;
                var markerWidth = Math.Round(2 * scale) / scale;
                var markerHeight = Math.Max(0, h - Math.Round(scale) / scale);
                var last = bounds.X + Math.Max(0, bar.Strip.ActualWidth - markerWidth);
                var markerX = Math.Round((x - markerWidth / 2) * scale) / scale;
                return new(pane.Selected, TabDrop.Center, index,
                    new PaneBounds(Math.Clamp(markerX, bounds.X, last), bounds.Y, markerWidth, markerHeight));
            }
            var body = bounds with { Y = bounds.Y + h, Height = bounds.Height - h };
            var side = body.Target(point.X, point.Y);
            if (_dropTarget is { Index: -1 } previous && previous.Tab == pane.Selected && previous.Side == side)
                return previous;
            var viewport = new PaneBounds(0, 0, _layout.ActualWidth, _layout.ActualHeight);
            return _workspace.PreviewMove(tab, pane, side, viewport, tab is MainWindow ? ToolsHeight : null) is { } preview
                ? new(pane.Selected, side, -1, preview) : null;
        }
        return null;
    }

    private void SetDropPreview(DropTarget? target)
    {
        // A pointer can move many times inside the same drop zone.
        if (target == _dropTarget) return;
        _dropTarget = target;
        _previewFade.Stop();
        _preview.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        if (target is null) return;

        Place(_preview, target.Bounds);
        // The narrow insertion marker stays solid and immediate during reordering.
        var insertion = target.Index >= 0;
        _preview.Children[0].Opacity = insertion ? 1 : .24;
        if (!insertion && _motionSettings.AnimationsEnabled) _previewFade.Begin();
    }

    private void OnWorkspaceMove(object sender, PointerRoutedEventArgs args)
    {
        if (_gesture is not { } gesture || gesture.Pointer.PointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(_pages).Position;
        var dx = point.X - gesture.Start.X;
        var dy = point.Y - gesture.Start.Y;
        if (!gesture.Moved && Math.Abs(dx) < 5 && Math.Abs(dy) < 5) return;
        if (gesture.Tab is { } tab)
        {
            if (_workspace.Zoomed) return;
            SetDropPreview(HitTest(tab, point));
        }
        else if (gesture.Split is { } split)
        {
            if (!gesture.Moved) _workspace.Remember();
            split.Resize(gesture.Initial + (split.Stacked ? dy : dx) / Math.Max(1, split.Available));
            ArrangeWorkspace();
        }
        else ResizeTools(gesture.Initial - dy);
        gesture.Moved = true;
    }

    private void OnWorkspaceRelease(object sender, PointerRoutedEventArgs args)
    {
        if (_gesture is not { } gesture || gesture.Pointer.PointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(_pages).Position;
        EndGesture(false);
        args.Handled = true;
        if (Blocked) return;
        if (gesture.Tab is not { } tab)
        {
            if (!gesture.Moved && gesture.Split is null && IsDoubleClick(_toolsHandle, gesture)) ToggleTools();
            return;
        }
        if (!_items.TryGetValue(tab, out var item)) return;
        if (gesture.Moved)
        {
            _clickedItem = null;
            if (HitTest(tab, point) is { } target) MoveTab(tab, target.Tab, target.Side, target.Index);
            return;
        }
        Select(tab);
        item.Focus(FocusState.Pointer);
        if (IsDoubleClick(item, gesture)) ToggleZoom(tab);
    }

    private bool IsDoubleClick(FrameworkElement item, Gesture gesture)
    {
        var now = Environment.TickCount64;
        var twice = ReferenceEquals(_clickedItem, item) && InspectorResizeInteractionPolicy.IsDoubleClick(
            TimeSpan.FromMilliseconds(now - _lastClick), TimeSpan.FromMilliseconds(MainWindow.GetDoubleClickTime()),
            _lastPointer, gesture.Pointer.PointerId, _lastPosition.X, _lastPosition.Y, gesture.Start.X, gesture.Start.Y, 8);
        _lastPointer = gesture.Pointer.PointerId;
        _lastClick = now;
        _lastPosition = gesture.Start;
        _clickedItem = twice ? null : item;
        return twice;
    }

    private void EndGesture(bool cancel)
    {
        if (_gesture is not { } gesture) return;
        _gesture = null;
        if (gesture.Grip?.Content is Border { Child: Border { Child: Border highlight } }) highlight.Opacity = 0;
        _layout.ReleasePointerCapture(gesture.Pointer);
        SetDropPreview(null);
        if (!cancel || !gesture.Moved || gesture.Tab is not null) return;
        if (gesture.Split is not null) _workspace.Undo();
        else
        {
            _toolsHeight = gesture.SavedToolsHeight;
            _toolsOpen = gesture.WasOpen;
        }
        RefreshWorkspace();
    }

    private void OnWorkspaceKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Let search, inspector and file drag handlers consume Escape first.
        if (e.Handled || e.KeyStatus.WasKeyDown || !_workspace.Zoomed || _active is null ||
            Blocked || !AppShortcuts.Matches(AppShortcutAction.EditorCancel, e.Key)) return;
        e.Handled = true;
        ToggleZoom(_active);
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed class SshPanelResize
{
    internal const double HandleSize = 8;
    internal ResizeHandleControl ResizeHandle { get; } = new()
    {
        IsTabStop = true,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly Border _grip = new() { Style = Style("WorkbenchAccentStyle"), CornerRadius = new(2), Opacity = .6 };
    private bool _below;
    private readonly FrameworkElement _panel;
    private double _defaultSize, _maximumSize;
    private double? _preferredWidth, _preferredHeight;
    private uint? _resizePointer;

    // Each tool owns its preferred sizes, but both use the same auto column
    // or bottom row. Only the available space can change the docking axis.
    internal void Arrange(double width, double height, double sideWidth)
    {
        const double minimumConsoleWidth = 200;
        var maxWidth = width - HandleSize - minimumConsoleWidth;
        var below = maxWidth < sideWidth;
        var maxHeight = height * .75;
        var preferred = below ? Math.Min(maxHeight, Math.Max(200, height * .5)) : sideWidth;
        Position(_panel);
        Position(ResizeHandle);
        var size = ArrangeResizeHandle(below, preferred, below ? maxHeight : maxWidth);
        _panel.Width = below ? double.NaN : size;
        _panel.Height = below ? size : double.NaN;
        _panel.Margin = below ? new Thickness(0, HandleSize, 0, 0) : new Thickness(HandleSize, 0, 0, 0);

        void Position(FrameworkElement element)
        {
            Grid.SetRow(element, below ? 1 : 0);
            Grid.SetColumn(element, below ? 0 : 1);
            Grid.SetColumnSpan(element, below ? 2 : 1);
        }
    }

    private double ArrangeResizeHandle(bool below, double defaultSize, double maximum)
    {
        if (_below != below) CancelResize();
        _below = below;
        _defaultSize = defaultSize;
        _maximumSize = maximum;
        ResizeHandle.SetHorizontal(!below);
        ResizeHandle.HorizontalAlignment = below ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        ResizeHandle.VerticalAlignment = below ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        ResizeHandle.Width = below ? double.NaN : HandleSize;
        ResizeHandle.Height = below ? HandleSize : double.NaN;
        _grip.Width = below ? 36 : 3;
        _grip.Height = below ? 3 : 36;
        // A temporary constraint (e.g. a smaller tab group) must not overwrite a user's size.
        return Fit((_below ? _preferredHeight : _preferredWidth) ?? defaultSize);
    }

    private double Fit(double size) => Math.Min(_maximumSize, Math.Max(_below ? 120 : 280, size));

    private void Resize(double size)
    {
        if (_below) _preferredHeight = _panel.Height = Fit(size);
        else _preferredWidth = _panel.Width = Fit(size);
    }

    private void ResetSize()
    {
        CancelResize();
        if (_below) { _preferredHeight = null; _panel.Height = Fit(_defaultSize); }
        else { _preferredWidth = null; _panel.Width = Fit(_defaultSize); }
    }

    private void CancelResize()
    {
        if (_resizePointer is null) return;
        _resizePointer = null;
        _grip.Opacity = .6;
        // Releasing capture inside SizeChanged can re-enter WinUI layout and
        // terminate the process. Ignore moves now and release after layout.
        ResizeHandle.DispatcherQueue.TryEnqueue(() =>
        {
            if (_resizePointer is null && ResizeHandle.IsLoaded)
                ResizeHandle.ReleasePointerCaptures();
        });
    }

    internal void SetVisible(bool visible)
    {
        if (!visible) CancelResize();
        ResizeHandle.Visibility = _panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    internal SshPanelResize(FrameworkElement panel, string name, string label)
    {
        _panel = panel;
        var handle = ResizeHandle;
        handle.Name = name;
        handle.Content = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = _grip };
        AutomationProperties.SetName(handle, label);
        handle.DoubleTapped += (_, e) =>
        {
            ResetSize();
            e.Handled = true;
        };
        double start = 0;
        double Position(PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(null).Position;
            return _below ? point.Y : point.X;
        }
        handle.PointerEntered += (_, _) => _grip.Opacity = 1;
        handle.PointerExited += (_, _) => { if (_resizePointer is null) _grip.Opacity = .6; };
        handle.PointerPressed += (_, e) =>
        {
            if (_resizePointer is not null || !e.GetCurrentPoint(null).Properties.IsLeftButtonPressed ||
                !handle.CapturePointer(e.Pointer)) return;
            _resizePointer = e.Pointer.PointerId;
            start = Position(e) + (_below ? _panel.ActualHeight : _panel.ActualWidth);
            _grip.Opacity = 1;
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_resizePointer != e.Pointer.PointerId) return;
            if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) { CancelResize(); return; }
            Resize(start - Position(e));
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (_resizePointer != e.Pointer.PointerId) return;
            EndResize(handle, e);
            handle.ReleasePointerCapture(e.Pointer);
        };
        handle.PointerCanceled += EndResize;
        handle.PointerCaptureLost += EndResize;
        void EndResize(object sender, PointerRoutedEventArgs e)
        {
            if (_resizePointer != e.Pointer.PointerId) return;
            _resizePointer = null;
            _grip.Opacity = .6;
            e.Handled = true;
        }
        handle.KeyDown += (_, e) =>
        {
            var delta = AppShortcuts.Matches(AppShortcutAction.DividerBack, e.Key) ? 20 :
                AppShortcuts.Matches(AppShortcutAction.DividerForward, e.Key) ? -20 : 0;
            if (delta == 0) return;
            Resize((_below ? _panel.Height : _panel.Width) + delta);
            e.Handled = true;
        };
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    internal const double HandleSize = 8;
    internal ResizeHandleControl ResizeHandle { get; } = new()
    {
        Name = "SftpResize", IsTabStop = true,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly Border _grip = new() { Style = Style("WorkbenchAccentStyle"), CornerRadius = new(2), Opacity = .6 };
    private bool _below;
    private double _maximumSize;
    private double? _preferredWidth, _preferredHeight;
    private uint? _resizePointer;

    internal double ArrangeResizeHandle(bool below, double defaultSize, double maximum)
    {
        if (_below != below) CancelResize();
        _below = below;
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
        if (_below) _preferredHeight = Panel.Height = Fit(size);
        else _preferredWidth = Panel.Width = Fit(size);
    }

    private void CancelResize()
    {
        if (_resizePointer is null) return;
        _resizePointer = null;
        _grip.Opacity = .6;
        // Releasing capture inside SizeChanged can re-enter WinUI layout and
        // terminate the process. Ignore moves now and release after layout.
        _queue.TryEnqueue(() =>
        {
            if (!_closed && _resizePointer is null && ResizeHandle.IsLoaded)
                ResizeHandle.ReleasePointerCaptures();
        });
    }

    private void ConfigureResizeHandle()
    {
        var handle = ResizeHandle;
        handle.Content = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = _grip };
        AutomationProperties.SetName(handle, UiText.Get("SftpResize", "Resize the file list with the mouse or arrow keys"));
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
            start = Position(e) + (_below ? Panel.ActualHeight : Panel.ActualWidth);
            _grip.Opacity = 1;
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (_resizePointer != e.Pointer.PointerId) return;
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
            Resize((_below ? Panel.Height : Panel.Width) + delta);
            e.Handled = true;
        };
    }
}

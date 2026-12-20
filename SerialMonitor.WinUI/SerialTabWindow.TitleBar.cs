using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    // Keep a window drag target even when TabView has switched to scrolling.
    private const double DragWidth = 32;
    private InputNonClientPointerSource? _captionInput;
    private XamlRoot? _captionRoot;
    private bool _dragRegionsQueued;

    private double TopRightInset => _captionInput is null ? 0 :
        DragWidth + Math.Max(0, AppWindow.TitleBar.RightInset) / (_captionRoot?.RasterizationScale ?? 1);

    private void InitializeTabTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        _captionInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _pages.Loaded += (_, _) =>
        {
            _captionRoot = _pages.XamlRoot;
            _captionRoot.Changed += OnTitleRootChanged;
            OnTitleRootChanged(_captionRoot, null);
        };
        _pages.Unloaded += (_, _) =>
        {
            if (_captionRoot is not null) _captionRoot.Changed -= OnTitleRootChanged;
            _captionRoot = null;
            _pages.LayoutUpdated -= UpdateDragRegions;
            _dragRegionsQueued = false;
        };
    }

    private void OnTitleRootChanged(XamlRoot sender, XamlRootChangedEventArgs? args)
    {
        if (_allowClose) return;
        // Even the smallest window must fit the picker, a drag gap and system buttons.
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } presenter &&
            AppWindow.TitleBar.RightInset > 0)
        {
            var frame = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
            var minimum = frame + AppWindow.TitleBar.RightInset + (int)Math.Ceiling((DragWidth + 64) * sender.RasterizationScale);
            if (presenter.PreferredMinimumWidth != minimum) presenter.PreferredMinimumWidth = minimum;
        }
        ArrangeWorkspace();
    }

    private void QueueDragRegions()
    {
        if (_captionRoot is null || _dragRegionsQueued) return;
        // One update after the strips have settled, never on routine log layouts.
        _dragRegionsQueued = true;
        _pages.LayoutUpdated += UpdateDragRegions;
    }

    private void UpdateDragRegions(object? sender, object e)
    {
        _pages.LayoutUpdated -= UpdateDragRegions;
        _dragRegionsQueued = false;
        if (_allowClose || _captionInput is null || _captionRoot is not { } root) return;

        int Pixels(double value) => (int)Math.Round(value * root.RasterizationScale);
        int Left(FrameworkElement element) => Pixels(element.TransformToVisual(_pages).TransformPoint(default).X);
        var limit = Pixels(_pages.ActualWidth) - AppWindow.TitleBar.RightInset;
        var regions = new List<RectInt32>();
        foreach (var bar in Headers)
        {
            if (bar.Row.Visibility != Visibility.Visible || (bar != _sharedHeader && bar.Pane?.Bounds.Y != 0)) continue;
            int start;
            if (bar.Compact.Visibility == Visibility.Visible)
            {
                var last = bar.Add.Visibility == Visibility.Visible ? bar.Add :
                    bar.Close.Visibility == Visibility.Visible ? bar.Close : bar.Picker;
                start = Left(last) + Pixels(last.ActualWidth);
            }
            else if (bar.Strip.TabStripFooter is FrameworkElement { IsLoaded: true } footer) start = Left(footer);
            else continue;
            // An overflow menu hides this pane's action stack. Its drag gap must
            // still end at this pane's edge, before any neighbouring picker.
            var end = Math.Min(limit, bar.Actions.Visibility == Visibility.Visible
                ? Left(bar.Actions) : Left(bar.Row) + Pixels(bar.Row.ActualWidth));
            if (end > start) regions.Add(new RectInt32(start, 0, end - start, Pixels(bar.Row.ActualHeight)));
        }
        // Windows can interpret an empty caption list as the entire title bar.
        // During a layout transition explicitly keep the client controls clickable.
        if (regions.Count == 0 && limit > 0 && AppWindow.TitleBar.Height > 0)
            _captionInput.SetRegionRects(NonClientRegionKind.Passthrough, [new RectInt32(0, 0, limit, AppWindow.TitleBar.Height)]);
        else _captionInput.ClearRegionRects(NonClientRegionKind.Passthrough);
        _captionInput.SetRegionRects(NonClientRegionKind.Caption, regions.ToArray());
    }
}

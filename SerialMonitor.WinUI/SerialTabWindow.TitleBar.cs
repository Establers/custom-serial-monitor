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
        DragWidth + AppWindow.TitleBar.RightInset / (_captionRoot?.RasterizationScale ?? 1);

    private void InitializeTabTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        _captionInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _pages.Loaded += (_, _) =>
        {
            _captionRoot = _pages.XamlRoot;
            _captionRoot.Changed += OnTitleRootChanged;
            ArrangeWorkspace();
        };
        _pages.Unloaded += (_, _) =>
        {
            if (_captionRoot is not null) _captionRoot.Changed -= OnTitleRootChanged;
            _captionRoot = null;
            _pages.LayoutUpdated -= UpdateDragRegions;
            _dragRegionsQueued = false;
        };
    }

    private void OnTitleRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ArrangeWorkspace();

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

        // TabView's footer starts after the last tab, scroll controls and +.
        // Only the empty parts of the top row belong to the window manager.
        int Pixels(double value) => (int)Math.Round(value * root.RasterizationScale);
        var regions = new List<RectInt32>();
        foreach (var bar in _bars)
        {
            if (bar.Row.Visibility != Visibility.Visible || bar.Pane?.Bounds.Y != 0 ||
                bar.Strip.TabStripFooter is not FrameworkElement footer || !footer.IsLoaded) continue;
            var start = Pixels(footer.TransformToVisual(_pages).TransformPoint(default).X);
            var end = Pixels(bar.Actions.TransformToVisual(_pages).TransformPoint(default).X);
            if (end > start) regions.Add(new RectInt32(start, 0, end - start, Pixels(bar.Row.ActualHeight)));
        }
        _captionInput.SetRegionRects(NonClientRegionKind.Caption, regions.ToArray());
    }
}

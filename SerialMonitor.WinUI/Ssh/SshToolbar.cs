using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// Measure the actual localized actions, including the optional log folder and
// the changing Connect/Cancel labels. Keep the same buttons and flyout anchors.
internal sealed partial class SshToolbar : Panel
{
    private const double Gap = 4;
    private readonly TextBlock _address, _status;
    private readonly Button[] _single, _connection, _tools;

    internal SshToolbar(TextBlock address, TextBlock status, Button find, Button connect,
        Button commands, Button files, Button agent, Button log, Button logFolder, Button disconnect)
    {
        _address = address;
        _status = status;
        _single = [find, connect, commands, files, agent, log, logFolder, disconnect];
        _connection = [connect, disconnect];
        _tools = [find, commands, files, agent, log, logFolder];
        Children.Add(address);
        Children.Add(status);
        foreach (var button in _single) Children.Add(button);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return LayoutRows(availableSize.Width, false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, true);
        return finalSize;
    }

    private static double Space(Button[] buttons) =>
        buttons.Where(b => b.Visibility == Visibility.Visible).Sum(b => b.DesiredSize.Width + Gap);

    private Size LayoutRows(double available, bool arrange)
    {
        var actions = Space(_single);
        var status = _status.Visibility == Visibility.Visible ? _status.DesiredSize.Width + Gap : 0;
        var width = double.IsFinite(available) ? available : actions + status + _address.DesiredSize.Width;
        var wrap = width < actions + status + Math.Min(100, _address.DesiredSize.Width);
        var first = wrap ? _connection : _single;
        var remaining = Math.Max(0, width - Space(first));
        var caption = Math.Min(status, Math.Max(0, remaining - Math.Min(80, remaining / 2)));
        var height = Math.Max(_address.DesiredSize.Height, _status.DesiredSize.Height);
        foreach (var button in _single) height = Math.Max(height, button.DesiredSize.Height);

        double x = 0, y = 0;
        void Place(UIElement element, double w)
        {
            if (arrange) element.Arrange(new Rect(x, y, Math.Max(0, w), height));
            x += w + Gap;
        }
        void NextRow()
        {
            x = 0;
            y += height + Gap;
        }
        void Buttons(Button[] buttons)
        {
            foreach (var button in buttons)
            {
                if (button.Visibility != Visibility.Visible) continue;
                var w = Math.Min(width, button.DesiredSize.Width);
                if (x > 0 && x + w > width + .01) NextRow();
                Place(button, w);
            }
        }

        Place(_address, remaining - caption);
        if (status > 0) Place(_status, caption - Gap);
        Buttons(first);
        if (wrap)
        {
            NextRow();
            Buttons(_tools);
        }
        return new Size(width, y + height);
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// Keep the connection controls together when a split pane needs a second row.
internal sealed partial class SshToolbar : Panel
{
    private const double Gap = 4;
    private readonly Ellipse _indicator = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _identity;
    private readonly TextBlock _status;
    private readonly FrameworkElement[] _single, _connection, _tools;
    private double _identityWidth, _statusWidth;

    internal SshToolbar(TextBlock address, TextBlock status, Button find, Button connect,
        Button commands, Button files, Button agent, Button log, Button logFolder, Button disconnect)
    {
        _identity = new Grid { ColumnSpacing = 6, Margin = new Thickness(4, 0, 0, 0) };
        _identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _identity.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(address, 1);
        _identity.Children.Add(_indicator);
        _identity.Children.Add(address);
        _status = status;
        var end = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { new Border { Style = SshUi.Style("CompactToolbarDividerStyle") }, disconnect }
        };
        _single = [find, connect, commands, files, agent, log, logFolder, end];
        _connection = [connect, end];
        _tools = [find, commands, files, agent, log, logFolder];
        Children.Add(_identity);
        Children.Add(status);
        foreach (var button in _single) Children.Add(button);
    }

    internal void SetIndicator(string style) => _indicator.Style = SshUi.Style(style);

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // Wrapping needs the full widths, even after we measure the text again
        // in the space left by the actions to let WinUI draw its ellipsis.
        _identityWidth = _identity.DesiredSize.Width;
        _statusWidth = _status.Visibility == Visibility.Visible ? _status.DesiredSize.Width + Gap : 0;
        return LayoutRows(availableSize.Width, false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, true);
        return finalSize;
    }

    private static double Space(FrameworkElement[] buttons) =>
        buttons.Where(b => b.Visibility == Visibility.Visible).Sum(b => b.DesiredSize.Width + Gap);

    private Size LayoutRows(double available, bool arrange)
    {
        var actions = Space(_single);
        var width = double.IsFinite(available) ? available : actions + _statusWidth + _identityWidth;
        var wrap = width < actions + _statusWidth + Math.Min(120, _identityWidth);
        var first = wrap ? _connection : _single;
        var remaining = Math.Max(0, width - Space(first));
        var caption = Math.Min(_statusWidth, Math.Max(0, remaining - Math.Min(80, remaining / 2)));
        if (!arrange)
        {
            _identity.Measure(new Size(remaining - caption, double.PositiveInfinity));
            if (_statusWidth > 0) _status.Measure(new Size(Math.Max(0, caption - Gap), double.PositiveInfinity));
        }
        var height = Math.Max(_identity.DesiredSize.Height, _status.DesiredSize.Height);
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
        void Buttons(FrameworkElement[] buttons)
        {
            foreach (var button in buttons)
            {
                if (button.Visibility != Visibility.Visible) continue;
                var w = Math.Min(width, button.DesiredSize.Width);
                if (x > 0 && x + w > width + .01) NextRow();
                Place(button, w);
            }
        }

        Place(_identity, remaining - caption);
        if (_statusWidth > 0) Place(_status, caption - Gap);
        Buttons(first);
        if (wrap)
        {
            NextRow();
            Buttons(_tools);
        }
        return new Size(width, y + height);
    }
}

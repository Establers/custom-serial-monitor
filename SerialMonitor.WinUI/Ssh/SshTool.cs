using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using LineIcon = Microsoft.UI.Xaml.Shapes.Path;

namespace SerialMonitor.WinUI;

// A 16-DIP outline and optional short caption. Preserve the button and flyout
// anchor when a connection, recording or share changes its action.
internal sealed partial class SshTool : StackPanel
{
    internal const string Search = "M11 6.7 A4.65 4.65 0 1 1 1.7 6.7 A4.65 4.65 0 1 1 11 6.7 Z M9.8 10.1 L14 14.3";
    internal const string Connect = "M6 4 V1.5 M10 4 V1.5 M3.5 5 H12.5 V7.5 A4.5 4.5 0 0 1 3.5 7.5 Z M8 12 V14.5";
    internal const string Reconnect = "M13.6 6.4 A5.8 5.8 0 1 0 13.5 10.2 M13.6 2.4 L13.6 6.4 9.6 6.4";
    internal const string Commands = "M2 3.2 L6.9 8 2 12.8 M8 12.8 L14 12.8";
    internal const string Folder = "M2.2 2.5 H6 L8.1 4.6 H13.8 Q14.5 4.6 14.5 5.5 V12.8 Q14.5 13.5 13.8 13.5 H2.2 Q1.5 13.5 1.5 12.8 V3.2 Q1.5 2.5 2.2 2.5 Z";
    internal const string Share = "M5.8 7.1 L10.5 4.5 M5.8 8.9 L10.5 11.5 M5.8 8 A2 2 0 1 1 1.8 8 A2 2 0 1 1 5.8 8 Z M14.3 3.5 A2 2 0 1 1 10.3 3.5 A2 2 0 1 1 14.3 3.5 Z M14.3 12.5 A2 2 0 1 1 10.3 12.5 A2 2 0 1 1 14.3 12.5 Z";
    internal const string Record = "M14.1 8 A6.1 6.1 0 1 1 1.9 8 A6.1 6.1 0 1 1 14.1 8 Z M10.35 8 A2.35 2.35 0 1 1 5.65 8 A2.35 2.35 0 1 1 10.35 8 Z";
    internal const string Stop = "M3 3 H13 V13 H3 Z";
    internal const string Cancel = "M3.5 3.5 L12.5 12.5 M12.5 3.5 L3.5 12.5";
    internal const string Disconnect =
        "M1.5 14.5 L3.7 12.3 M2.8 8.9 L4.4 7.3 8.7 11.6 7.1 13.2 Q5.8 14.5 3.6 12.3 Q1.5 10.2 2.8 8.9 Z " +
        "M5.5 8.4 L7.2 6.7 M7.6 10.5 L9.3 8.8 M14.5 1.5 L12.4 3.6 M7.6 4.7 L9 3.3 Q10.4 1.9 12.5 4 " +
        "Q14.6 6.1 13.2 7.5 L11.8 8.9 Z M1.5 2 L3.6 4.1 M12.2 12.1 L14.3 14.2";

    private readonly LineIcon _icon = new();
    private readonly TextBlock _caption = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private string? _path;
    private bool _active;

    private SshTool()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 5;
        Children.Add(_icon);
        Children.Add(_caption);
    }

    // A Path does not inherit the presenter's foreground. Keep the stroke
    // theme-bound even when the text caption is collapsed.
    private void UpdateStroke(bool enabled) =>
        _icon.Style = SshUi.Style(!enabled ? "CompactDisabledLineIconStyle" :
            _active ? "CompactActiveLineIconStyle" : "CompactLineIconStyle");

    internal static Button Create(string name, string path, string label, string caption = "")
    {
        var button = SshUi.Button("", name);
        Set(button, path, label, caption);
        return button;
    }

    internal static void Set(Button button, string path, string label, string caption = "", bool active = false)
    {
        if (button.Content is not SshTool tool)
        {
            button.Content = tool = new SshTool();
            button.IsEnabledChanged += static (sender, args) =>
                ((SshTool)((Button)sender).Content).UpdateStroke((bool)args.NewValue);
        }
        if (tool._path != path)
        {
            tool._icon.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), path);
            tool._path = path;
        }
        tool._caption.Text = caption;
        tool._caption.Visibility = caption.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        tool._active = active;
        tool.UpdateStroke(button.IsEnabled);
        button.Style = SshUi.Style(active ? "CompactActiveToolButtonStyle" : "CompactToolButtonStyle");
        SshUi.LabelIcon(button, label);
    }
}

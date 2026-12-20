using System.Collections;
using Windows.Graphics;

public static partial class StartupHook
{
    private static async Task CheckToolPanelSpaceAsync(object host, object window, string show, string hide)
    {
        var app = Get(host, "AppWindow");
        var original = (SizeInt32)Get(app, "Size");
        var scale = (double)Get(Get(window, "XamlRoot"), "RasterizationScale");
        var bar = ((IList)Field(host, "_bars"))[0]!;
        var button = Get(bar, "Tools");
        var panel = Field(window, "InspectorPanel");
        var indicator = Call(button, "FindName", "PanelFill")!;
        var dock = Field(window, "_inspectorDockPosition").GetType();
        string Label() => (string)Xaml("Automation.AutomationProperties").GetMethod("GetName")!.Invoke(null, [button])!;
        async Task Resize(SizeInt32 size)
        {
            Call(app, "Resize", size);
            await Task.Delay(350);
            Call(window, "UpdateLayout");
        }

        foreach (var position in new[] { "Left", "Right", "Bottom" })
        {
            Call(window, "DockInspector", Enum.Parse(dock, position));
            var side = position != "Bottom";
            var small = new SizeInt32((int)((side ? 270 : 960) * scale), (int)((side ? 460 : 190) * scale));
            foreach (var collapsed in new[] { false, true })
            {
                if (collapsed) Call(window, "ToggleInspectorCollapsed");
                var revision = Field(window, "_inspectorLayoutRevision");
                await Resize(small);
                Check(!ShownInRow(panel) && !ShownInRow(indicator) && !(bool)Get(button, "IsEnabled") &&
                    Label().Length > 0 && Label() != show && Label() != hide, $"{position} has no room for tools");
                if (!ShownInRow(Get(bar, "Actions")))
                {
                    var menu = Get(Get(bar, "Picker"), "Flyout");
                    Call(host, "PopulateTabPicker", bar, menu);
                    var entry = ((IEnumerable)Get(menu, "Items")).Cast<object>().Single(i => (string)Get(i, "Name") == "TabTools");
                    Check(!(bool)Get(entry, "IsEnabled") && (string)Get(entry, "Text") == Label(),
                        "Compact tools action matches the disabled button");
                }
                Call(window, "ToggleInspectorCollapsed");
                await Resize(original);
                Check(Equals(revision, Field(window, "_inspectorLayoutRevision")) &&
                    (bool)Field(window, "_isInspectorCollapsed") == collapsed, "Temporary constraints do not save a preference");
                Check((bool)Get(button, "IsEnabled") && ShownInRow(indicator) != collapsed &&
                    ShownInRow(panel) != collapsed && Label() == (collapsed ? show : hide),
                    $"{position} restores the previous panel and button state");
            }
        }
        Call(window, "ToggleInspectorCollapsed");
    }
}

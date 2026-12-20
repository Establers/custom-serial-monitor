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
        var tabs = Field(window, "InspectorTabView");
        var previousTab = Get(tabs, "SelectedItem");
        var settings = Field(window, "SettingsTabViewItem");
        var notice = Field(window, "UpdateStatusButton");
        var previousVisibility = Get(notice, "Visibility");
        var help = Xaml("Automation.AutomationProperties").GetMethod("GetHelpText")!;
        Set(notice, "Visibility", Enum.Parse(Xaml("Visibility"), "Visible"));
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
                Set(tabs, "SelectedItem", settings);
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
                Check(ShownInRow(notice) && !(bool)Get(notice, "IsEnabled") &&
                    Equals(help.Invoke(null, [notice]), Label()), $"{position} notice explains why tools cannot open");
                // Exercise a click queued before the resize, even though new clicks are disabled.
                var editor = Field(window, "CommandTextBox");
                FocusGroupControl(editor);
                Call(window, "UpdateStatusButton_Click", notice, null);
                Check(Get(tabs, "SelectedItem") == settings && Get(editor, "FocusState").ToString() != "Unfocused",
                    $"Constrained notice preserves Settings and TX focus (collapsed={collapsed})");
                Call(window, "ToggleInspectorCollapsed");
                await Resize(original);
                Check(Equals(revision, Field(window, "_inspectorLayoutRevision")) &&
                    (bool)Field(window, "_isInspectorCollapsed") == collapsed, "Temporary constraints do not save a preference");
                Check((bool)Get(button, "IsEnabled") && ShownInRow(indicator) != collapsed &&
                    ShownInRow(panel) != collapsed && Label() == (collapsed ? show : hide),
                    $"{position} restores the previous panel and button state");
                Check((bool)Get(notice, "IsEnabled") && string.IsNullOrEmpty((string?)help.Invoke(null, [notice])) &&
                    Get(tabs, "SelectedItem") == settings, "Restoring space enables the notice without changing tabs");
                if (!side)
                {
                    Press(notice);
                    await Until(() => ShownInRow(panel) && Get(tabs, "SelectedItem") == Field(window, "AboutTabViewItem"),
                        $"Restored notice opens About (collapsed={collapsed})");
                }
            }
        }
        Set(tabs, "SelectedItem", previousTab);
        Set(notice, "Visibility", previousVisibility);
    }
}

using System.Collections;

public static partial class StartupHook
{
    private static async Task CheckFirstUseAsync(object window, object tabs)
    {
        var button = Field(window, "SearchHitButton");
        var source = window.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.AppToolTipService")!;
        var configured = source.GetMethod("GetToolTip")!.Invoke(null, [button]);
        Check(configured is string { Length: > 0 } && NativeTip(button) is null,
            "Unvisited search controls keep their localized text without constructing a native tooltip");
        var protocol = Get(Field(window, "ProtocolTabViewItem"), "Content");
        var settings = Field(window, "SettingsForm");
        var log = Field(window, "LogForm");
        Check(Field(protocol, "PacketList") is null, "Unvisited protocol view has no packet list");

        async Task Select(string tab, Func<bool> ready)
        {
            var item = Field(window, tab + "TabViewItem");
            Set(tabs, "SelectedItem", item);
            bool Active() => ReferenceEquals(Get(tabs, "SelectedItem"), item) &&
                (bool)Get(Get(item, "Content"), "IsLoaded") && ready();
            for (int i = 0; i < 100 && !Active(); i++) await Task.Delay(50);
            Check(Active(), tab + " usable on selection");
        }

        await Select("Protocol", () => Field(protocol, "PacketList") is not null && Field(protocol, "_timer") is { } timer && (bool)Get(timer, "IsRunning"));
        var packets = Field(protocol, "PacketList");
        await Select("Sequences", () => Field(window, "SequenceRepeatCountTextBox") is not null);
        await Select("Rules", () => Field(window, "LogRuleListView") is not null);
        await Select("Bridge", () => Get(Field(window, "BridgeFormScrollViewer"), "Content")?.GetType().Name == "StackPanel");
        await Select("Log", () => Field(window, "LogDirectoryBox") is not null);
        Check(((IEnumerable)Get(log, "Sections")).Cast<object>().Count() == 3, "Three log sections");
        Set(Field(log, "WideSections"), "SelectedIndex", 1);
        await Select("Settings", () => Field(window, "LogMemoryBox") is not null);
        Check(((IEnumerable)Get(settings, "Sections")).Cast<object>().Count() == 5, "Five settings sections");
        Set(Field(settings, "WideSections"), "SelectedIndex", 3);
        var memory = Field(window, "LogMemoryBox");
        await Task.Delay(250);
        Check((bool)Get(memory, "IsLoaded") && Get(memory, "Text").ToString()!.Length > 0, "Settings bindings are active");
        await Select("Protocol", () => (bool)Get(protocol, "IsLoaded"));
        Check(ReferenceEquals(packets, Field(protocol, "PacketList")), "Protocol content survives reselection");
        await Select("Log", () => (bool)Get(log, "IsLoaded"));
        Check((int)Get(Field(log, "WideSections"), "SelectedIndex") == 1, "Log remembers its section");
        await Select("Settings", () => (bool)Get(settings, "IsLoaded"));
        Check(ReferenceEquals(memory, Field(window, "LogMemoryBox")) &&
            (int)Get(Field(settings, "WideSections"), "SelectedIndex") == 3, "Settings controls and section retained");
    }

    private static object? NativeTip(object button) =>
        button.GetType().Assembly.GetType("Microsoft.UI.Xaml.Controls.ToolTipService")!
            .GetMethod("GetToolTip")!.Invoke(null, [button]);

    private static void CheckSearchBindings(object window)
    {
        var button = Field(window, "SearchHitButton");
        var source = window.GetType().Assembly.GetType("SerialMonitor.WinUI.Infrastructure.AppToolTipService")!;
        var original = source.GetMethod("GetToolTip")!.Invoke(null, [button]);
        var set = source.GetMethod("SetToolTip")!;
        var tip = NativeTip(button);
        Check(tip is not null && Equals(Get(tip, "Content"), original), "First display creates the localized tooltip");
        var key = source.GetField("StateProperty", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static)!.GetValue(null);
        var state = Call(button, "GetValue", key)!;
        Call(state, "BeginHover");
        var timer = Field(state, "_timer");
        Check((bool)Get(timer, "IsRunning"), "First hover starts the mouse delay");
        set.Invoke(null, [button, "changed"]);
        Check(ReferenceEquals(tip, NativeTip(button)) && (string)Get(tip!, "Content") == "changed" &&
            ReferenceEquals(timer, Field(state, "_timer")), "Live tooltip updates preserve the tip and delay");
        set.Invoke(null, [button, null]);
        Check(NativeTip(button) is null && !(bool)Get(timer, "IsRunning"),
            "Removing a tooltip clears native state and cancels a pending hover");
        set.Invoke(null, [button, original]);
        var list = Field(window, "SearchResultsListView");
        var panel = Get(list, "ItemsPanelRoot");
        var visible = (int)Get(panel, "LastVisibleIndex") - (int)Get(panel, "FirstVisibleIndex") + 1;
        var prepared = ((IEnumerable)Get(panel, "Children")).Cast<object>().Count();
        Check(visible > 0 && prepared <= 3 * visible + 3,
            $"Search keeps at most three viewports ready, with rounding allowance ({prepared} for {visible} visible)");
    }
}

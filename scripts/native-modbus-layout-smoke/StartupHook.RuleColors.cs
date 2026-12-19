using System.Collections;
using System.Reflection;
using Windows.Foundation;
using Windows.Graphics;

public static partial class StartupHook
{
    private static object[] ColorButtons(object grid) =>
        Tree(grid).Where(e => e.GetType().Name == "RadioButton" && Visible(e)).ToArray();

    private static void CheckPalette(object grid, bool background)
    {
        var buttons = ColorButtons(grid);
        var reset = background ? "(none)" : "Default";
        if (buttons.Length != 10 || buttons.Select(b => P(b, "Tag")).Distinct().Count() != 10 ||
            P(buttons[0], "Tag") as string != reset || buttons.Count(b => P(b, "IsChecked") is true) != 1)
            Issue("expected one reset, nine colors and a single selection in " + P(grid, "Name"));
        foreach (var button in buttons)
        {
            var bounds = (Rect)Call(Call(button, "TransformToVisual", grid)!, "TransformBounds",
                new Rect(0, 0, N(button, "ActualWidth"), N(button, "ActualHeight")))!;
            if (bounds.Width < 23 || bounds.Height < 23 || bounds.Left < -1 ||
                bounds.Right > N(grid, "ActualWidth") + 1 || bounds.Bottom > N(grid, "ActualHeight") + 1)
                Issue($"color choice clipped: {P(button, "Tag")}");
            if (string.IsNullOrWhiteSpace(FieldCaption(button)) || !HasTooltip(button)) Issue("missing color label");
            if (P(button, "Tag") as string == reset) continue;
            var tile = P(button, "Content")!;
            if (N(tile, "ActualWidth") < 18 || N(tile, "ActualHeight") < 18 ||
                P(P(tile, "Background")!, "Color") is not Windows.UI.Color { A: 255 })
                Issue("missing solid color swatch for " + P(button, "Tag"));
            if ((N(P(tile, "Child")!, "Opacity") > 0) != (P(button, "IsChecked") is true))
                Issue("color checkmark does not match selection");
        }
    }

    private static void PickColor(object grid, string key)
    {
        var choice = ColorButtons(grid).Single(b => P(b, "Tag") as string == key);
        var peer = New("Microsoft.UI.Xaml.Automation.Peers.RadioButtonAutomationPeer", choice);
        var select = Call(peer, "GetPattern", Enum.Parse(FindType("Microsoft.UI.Xaml.Automation.Peers.PatternInterface"), "SelectionItem"))!;
        FindType("Microsoft.UI.Xaml.Automation.Provider.ISelectionItemProvider").GetMethod("Select")!.Invoke(select, null);
        GC.KeepAlive(peer);
    }

    private static async Task AuditRuleColors(object window, SizeInt32 size, string suffix)
    {
        var vm = Field(window, "_viewModel");
        if (!StartupProperty<string>(vm, "CurrentProfilePath").StartsWith(
            Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Rule color checks require an isolated profile.");
        var rules = (IList)P(vm, "LogRules")!;
        var colors = (IEnumerable<string>)P(vm, "HighlightColorPresets")!;
        var sequences = Array.CreateInstance(FindType("SerialMonitor.WinUI.Models.CommandSequence"), 0);
        var tabs = Field(window, "InspectorTabView");
        var tab = Field(window, "RulesTabViewItem");
        var panel = P(tab, "Content")!;
        Call(P(window, "AppWindow")!, "Resize", size);
        if ((bool)Field(window, "_isInspectorCollapsed"))
            window.GetType().GetMethod("ToggleInspectorCollapsed", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);
        S(tabs, "SelectedItem", tab);
        await Settle(panel);
        window.GetType().GetMethod("CommitInspectorResize", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [230d]);

        foreach (var theme in new[] { "Dark", "Light" })
        {
            Case = "rule-colors-" + theme + suffix;
            S(Field(window, "Root"), "RequestedTheme", theme);
            S(panel, "RequestedTheme", theme);
            // RenderTargetBitmap omits the Mica backdrop beneath the translucent table.
            byte shade = theme == "Dark" ? (byte)32 : (byte)245;
            S(panel, "Background", New("Microsoft.UI.Xaml.Media.SolidColorBrush", Windows.UI.Color.FromArgb(255, shade, shade, shade)));
            rules.Clear();
            void Add(string name, string keyword, string foreground, string? background)
            {
                var rule = New("SerialMonitor.WinUI.Models.LogRule");
                S(rule, "Name", name); S(rule, "Keyword", keyword);
                S(rule, "ForegroundColor", foreground); S(rule, "BackgroundColor", background);
                S(rule, "UseForEvent", keyword == "ERROR"); S(rule, "UseAsViewFilter", keyword == "WARN");
                S(rule, "MatchDirection", "RxOnly");
                rules.Add(rule);
            }
            Add("통신 오류", "ERROR", "Default", "Red");
            Add("온도 경고", "WARN", "Orange", null);
            Add("연결 완료", "READY", "Green", null);
            Add("센서 응답", "TEMP=", "Default", null);
            S(vm, "SelectedLogRule", rules[1]);
            await Settle(panel);
            if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
                await CaptureElement(panel, Case + "-tab");
            var id = P(rules[1]!, "TabRuleId");
            async Task ChangeCell(bool background, string choice, string? shot = null)
            {
                var cell = Tree(Field(window, "LogRuleListView")).Single(x => x.GetType().Name == "RuleColorButton" &&
                    ReferenceEquals(P(x, "DataContext"), rules[1]) && P(x, "Tag") as string == (background ? "Background" : "Foreground"));
                if (shot is null) Call(cell, "Focus", Enum.Parse(FindType("Microsoft.UI.Xaml.FocusState"), "Keyboard"));
                InvokeDefinitionButton(cell);
                await Task.Delay(350);
                var popups = (IEnumerable)FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper")
                    .GetMethod("GetOpenPopupsForXamlRoot")!.Invoke(null, [P(panel, "XamlRoot")])!;
                var menu = popups.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                    .Single(x => P(x, "Name")?.ToString() == "QuickColorChoices" && Visible(x));
                CheckPalette(menu, background);
                if (shot is null && !ColorButtons(menu).Any(b => P(b, "IsChecked") is true && P(b, "FocusState")?.ToString() == "Keyboard"))
                    Issue("keyboard-opened menu did not focus the selected color");
                if (shot is not null) await CaptureFlyoutSurface(menu, Case + shot);
                PickColor(menu, choice);
                await Task.Delay(250);
                await Settle(panel);
                if (!Equals(P(rules[1]!, "TabRuleId"), id) || !Equals(P(rules[1]!, background ? "BackgroundColor" : "ForegroundColor"),
                        choice == "(none)" ? null : choice) || P(rules[0]!, "BackgroundColor") as string != "Red")
                    Issue("quick color change lost the target or modified another rule");
            }
            await ChangeCell(true, "Blue", "-menu");
            await ChangeCell(true, "(none)");
            await ChangeCell(false, "Default", "-foreground");
            await ChangeCell(false, "Orange");

            var source = rules[1]!;
            var editor = New("SerialMonitor.WinUI.Views.LogRuleDialog", source, colors, sequences);
            S(editor, "Title", "룰 편집"); S(editor, "RequestedTheme", theme);
            var name = Case;
            await RuleDialog(editor, name + "-editor", async () =>
            {
                var foreground = Field(editor, "ForegroundBox");
                var background = Field(editor, "BackgroundBox");
                await CaptureDialog(editor, name + "-original");
                var sample = Field(editor, "ColorPreview");
                var original = P(P(sample, "Background")!, "Color");
                PickColor(foreground, "Default");
                PickColor(background, "Blue");
                await Settle(editor);
                if (Equals(original, P(P(sample, "Background")!, "Color"))) Issue("color preview is stale");
            });
            if (P(editor, "Rule") is not null || P(source, "ForegroundColor") as string != "Orange" || P(source, "BackgroundColor") is not null)
                Issue("cancelling a rule edit changed the source");

            var save = New("SerialMonitor.WinUI.Views.LogRuleDialog", source, colors, sequences);
            S(save, "XamlRoot", P(Root, "XamlRoot"));
            Call(save, "ShowAsync");
            try
            {
                await Settle(save);
                PickColor(Field(save, "ForegroundBox"), "Cyan");
                PickColor(Field(save, "BackgroundBox"), "Magenta");
                InvokePrimary(save);
                await Settle(save);
                if (P(save, "Rule") is not { } result || P(result, "ForegroundColor") as string != "Cyan" ||
                    P(result, "BackgroundColor") as string != "Magenta" || P(result, "Keyword") as string != "WARN")
                    Issue("saving color choices did not preserve the rule");
            }
            finally { Call(save, "Hide"); await Task.Delay(150); }
            Results.Add(new { name, width = N(panel, "ActualWidth"), height = N(panel, "ActualHeight") });
            Save();
        }
    }
}

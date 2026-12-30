using System.Collections;
using System.Reflection;
using Windows.Foundation;
using Windows.Graphics;

public static partial class StartupHook
{
    private static async Task CheckQuickCommand(object window, SizeInt32 size, string suffix)
    {
        var root = Field(window, "Root");
        Call(P(window, "AppWindow")!, "Resize", size);
        await Settle(root);
        var key = P(P(Field(window, "_viewModel"), "AllVisibleLogFilterOption")!, "Key");
        var examples = new[] { "ERROR", "WARN", "READY", "Timeout", "CRC", "Sensor 1", "Sensor 2", "Sensor 3", "Sensor 4", "Sensor 5" };
        var options = examples.Select(name => New("SerialMonitor.WinUI.ViewModels.VisibleLogFilterOption", key, name, null)).ToArray();
        await Flyout(window, "VisibleLogFilterFlyout", "VisibleLogFilterButton", "log-filter" + suffix, async content =>
        {
            var list = Tree(content).Single(e => e.GetType().Name == "ItemsControl");
            S(list, "ItemsSource", options);
            await Settle(content);
            if (Tree(list).Count(e => e.GetType().Name == "CheckBox" && Math.Abs(N(e, "ActualHeight") - 24) <= 1) != options.Length ||
                Tree(content).Any(e => e.GetType().Name == "ScrollViewer" && N(e, "ScrollableHeight") > 1))
                Issue("ten sample filters should fit the list at 24 DIP each");
            await CaptureFlyoutSurface(content, "log-filter" + suffix);
        });
        Case = "quick-command" + suffix;
        var bar = Field(window, "QuickBar");
        var add = ((IEnumerable)P(bar, "Children")!).Cast<object>().First();
        if (!Visible(add) || add.GetType().Name != "Button" || !HasTooltip(add) ||
            P(add, "Content") is not { } icon || P(icon, "Glyph") as string != "\uE710" || !Visible(icon))
            Issue("the quick command bar must start with a visible Add icon and tooltip");
        if (Environment.GetEnvironmentVariable("SERIAL_DIALOG_SCREENSHOTS") == "1")
            await CaptureElement(bar, "quick-toolbar" + suffix);

        await CheckQuickCommandEditor(window, Case);
        if (size.Width == 800)
        {
            await CheckQuickCommandEditor(window, "quick-command-reserved", "Ctrl+F");
            var scale = N(P(root, "XamlRoot")!, "RasterizationScale");
            Call(P(window, "AppWindow")!, "Resize", new SizeInt32((int)Math.Round(350 * scale), size.Height));
            await Settle(root);
            await CheckQuickCommandEditor(window, "quick-command-narrow", "Ctrl+1");
            await CheckQuickCommandEditor(window, "quick-command-narrow-reserved", "Ctrl+F");
        }
    }

    private static async Task CheckQuickCommandEditor(object window, string name, string? shortcut = null)
    {
        Case = name;
        var root = Field(window, "Root");
        var hex = name == "quick-command-800x600";
        var payload = hex ? "AA 55 00 FF" : "status";
        var command = New("SerialMonitor.WinUI.Models.TxCommand", "장치 상태", payload);
        if (hex || name == "quick-command-1280x900")
        {
            S(command, "Group", "장치 진단");
            S(command, "TxMode", Enum.Parse(FindType("SerialMonitor.WinUI.Models.TxSendMode"), hex ? "Hex" : "Terminal"));
            S(command, "LineEndingMode", Enum.Parse(FindType("SerialMonitor.WinUI.Models.TxLineEndingMode"), hex ? "None" : "Crlf"));
        }
        S(command, "OptionalShortcut", shortcut);
        var show = window.GetType().GetMethod("ShowSavedCommandDialogAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)show.Invoke(window, ["빠른 명령 편집", command])!;
        var getPopups = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object? surface = null;
        for (var i = 0; i < 80 && surface is null; i++)
        {
            await Task.Delay(30);
            var popups = (IEnumerable)getPopups.Invoke(null, [P(root, "XamlRoot")])!;
            surface = popups.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                .FirstOrDefault(e => P(e, "Name")?.ToString() == "BackgroundElement" && Tree(e).Any(c => P(c, "Text")?.ToString() == payload));
        }
        if (surface is null) throw new InvalidOperationException("The sample quick command dialog did not open.");
        await Settle(surface);
        var inputs = Tree(surface).Where(e => e.GetType().Name is "ComboBox" or "TextBox" or "ShortcutRecorder" && Visible(e)).ToArray();
        var layout = P(surface, "Parent")!;
        Rect Bounds(object field) => (Rect)Call(Call(field, "TransformToVisual", layout)!, "TransformBounds",
            new Rect(0, 0, N(field, "ActualWidth"), N(field, "ActualHeight")))!;
        var available = N(layout, "ActualWidth");
        var dialog = Bounds(surface);
        if (dialog.Left < -1 || dialog.Right > available + 1 || Math.Abs(dialog.Width - Math.Min(448, available)) > 1)
            Issue($"quick command dialog [{dialog.Left}, {dialog.Right}] must fit {available} DIP up to 448 DIP");
        var bounds = inputs.Select(Bounds).ToArray();
        if (bounds.Length != 6 || bounds.Any(b => Math.Abs(b.Height - 24) > 1 ||
            Math.Abs(b.Left - bounds[0].Left) > 1 || Math.Abs(b.Right - bounds[0].Right) > 1))
            Issue("quick command fields must be 24 DIP high and aligned at both edges");
        var recorder = inputs.Single(e => e.GetType().Name == "ShortcutRecorder");
        var combos = inputs.Where(e => e.GetType().Name == "ComboBox").ToArray();
        if (combos.Length != 2 || (bool)P(combos[1], "IsEnabled")! == hex)
            Issue("line endings must be disabled only for a fixed HEX command");
        var record = Field(recorder, "_recordButton");
        var clear = Field(recorder, "_clearButton");
        bool Fits(object button) => Visible(button) && Bounds(button).Left >= -1 && Bounds(button).Right <= available + 1;
        if (!Fits(record) || (shortcut is null ? Visible(clear) : !Fits(clear)))
            Issue("the record button and any assigned shortcut's Clear button must fit the window");
        var label = FindType("Microsoft.UI.Xaml.Automation.AutomationProperties").GetMethod("GetLabeledBy")!.Invoke(null, [recorder])
            ?? throw new InvalidOperationException("The shortcut field has no associated label.");
        double CenterY(Rect rect) => (rect.Top + rect.Bottom) / 2;
        var offset = CenterY(Bounds(label)) - CenterY(Bounds(record));
        if (Math.Abs(offset) > 1) Issue($"shortcut label is {offset} DIP from the record button's center");
        bool HasWarning() => Tree(surface).Any(e => e.GetType().Name == "TextBlock" && Visible(e) &&
            P(e, "Text") is string text && text.Contains("Ctrl+F") && text != "Ctrl+F");
        if (shortcut == "Ctrl+F" && !HasWarning())
            Issue("the reserved shortcut warning must be visible");
        var width = N(surface, "ActualWidth");
        var height = N(surface, "ActualHeight");
        await CaptureDialog(surface, Case);
        if (shortcut is not null)
        {
            InvokeDefinitionButton(clear);
            await Settle(surface);
            if (P(recorder, "Shortcut") is not null || Visible(clear) || HasWarning())
                Issue("clearing a shortcut must also hide Clear and the shortcut warning");
        }
        var close = Tree(surface).Single(e => P(e, "Name")?.ToString() == "CloseButton");
        InvokeDefinitionButton(close);
        await task.WaitAsync(TimeSpan.FromSeconds(4));
        if (P(task, "Result") is not null) Issue("Cancel returned an edited quick command");
        Results.Add(new { name, width, height, available, offset });
    }
}

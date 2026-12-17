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

        var command = New("SerialMonitor.WinUI.Models.TxCommand", "장치 상태", "status");
        var show = window.GetType().GetMethod("ShowSavedCommandDialogAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var task = (Task)show.Invoke(window, ["빠른 명령 편집", command])!;
        var getPopups = FindType("Microsoft.UI.Xaml.Media.VisualTreeHelper").GetMethod("GetOpenPopupsForXamlRoot")!;
        object? surface = null;
        for (var i = 0; i < 80 && surface is null; i++)
        {
            await Task.Delay(30);
            var popups = (IEnumerable)getPopups.Invoke(null, [P(root, "XamlRoot")])!;
            surface = popups.Cast<object>().Select(p => P(p, "Child")).OfType<object>().SelectMany(Tree)
                .FirstOrDefault(e => P(e, "Name")?.ToString() == "BackgroundElement" && Tree(e).Any(c => P(c, "Text")?.ToString() == "status"));
        }
        if (surface is null) throw new InvalidOperationException("The sample quick command dialog did not open.");
        await Settle(surface);
        var inputs = Tree(surface).Where(e => e.GetType().Name is "ComboBox" or "TextBox" or "ShortcutRecorder" && Visible(e)).ToArray();
        Rect Bounds(object field) => (Rect)Call(Call(field, "TransformToVisual", surface)!, "TransformBounds",
            new Rect(0, 0, N(field, "ActualWidth"), N(field, "ActualHeight")))!;
        var bounds = inputs.Select(Bounds).ToArray();
        if (bounds.Length != 4 || bounds.Any(b => Math.Abs(b.Height - 24) > 1 ||
            Math.Abs(b.Left - bounds[0].Left) > 1 || Math.Abs(b.Right - bounds[0].Right) > 1))
            Issue("quick command fields must be 24 DIP high and aligned at both edges");
        var recorder = inputs.Single(e => e.GetType().Name == "ShortcutRecorder");
        if (Tree(recorder).Count(e => e.GetType().Name == "Button" && Visible(e)) != 1)
            Issue("a shortcut with no key assigned should show only the record button");
        var width = N(surface, "ActualWidth");
        var height = N(surface, "ActualHeight");
        await CaptureDialog(surface, Case);
        var close = Tree(surface).Single(e => P(e, "Name")?.ToString() == "CloseButton");
        InvokeDefinitionButton(close);
        await task.WaitAsync(TimeSpan.FromSeconds(4));
        if (P(task, "Result") is not null) Issue("Cancel returned an edited quick command");
        Results.Add(new { name = Case, width, height });
    }
}

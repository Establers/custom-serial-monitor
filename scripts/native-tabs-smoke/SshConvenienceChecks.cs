using System.Collections;
using Windows.Foundation;

public static partial class StartupHook
{
    // Opt-in only. Keep all injected input over the disposable test window.
    private static async Task ClickPanelAsync(object target, bool back = false)
    {
        var app = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        var location = (Point)Call(Call(target, "TransformToVisual", (object?)null)!, "TransformPoint",
            new Point((double)Get(target, "ActualWidth") / 2, (double)Get(target, "ActualHeight") / 2))!;
        var scale = (double)Get(Get(target, "XamlRoot"), "RasterizationScale");
        var point = new System.Drawing.Point((int)(location.X * scale), (int)(location.Y * scale));
        if (app == 0 || !ClientToScreen(app, ref point) || !GetCursorPos(out var saved) ||
            GetAncestor(WindowFromPoint(point), 2) != app) throw new InvalidOperationException("Test target not visible");
        try
        {
            MoveMouse(point.X, point.Y);
            await Task.Delay(110);
            for (int i = 0; i < (back ? 1 : 2); i++)
            {
                Check(GetCursorPos(out var at) && at == point && GetAncestor(WindowFromPoint(at), 2) == app,
                    "Cursor over fixture control");
                mouse_event(back ? 0x80u : 2u, 0, 0, back ? 1u : 0, 0);
                mouse_event(back ? 0x100u : 4u, 0, 0, back ? 1u : 0, 0);
                await Task.Delay(70);
            }
        }
        finally { SetCursorPos(saved.X, saved.Y); }
        await Task.Delay(200);
    }

    private static async Task FolderShortcutAsync(byte key, int scanCode)
    {
        var previous = new byte[256];
        Check(GetKeyboardState(previous), "Read test UI thread key state");
        var state = (byte[])previous.Clone();
        state[0x12] = state[0xA4] = 0x80;
        try
        {
            Check(SetKeyboardState(state), "Hold Alt in the fixture only");
            PostSetupKey(key, scanCode);
            await Task.Delay(160);
        }
        finally { Check(SetKeyboardState(previous), "Release fixture Alt"); }
    }

    private static async Task CheckFileShortcutsAsync(object tab, object browser, object serial, string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "files", "navigation"));
        folder.CreateSubdirectory("child/sub");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, ".env"), "sample");
        for (int i = 0; i < 120; i++)
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, $"uart.{i:D3}.log"), "boot");
        var path = Field(browser, "_path");
        var list = Field(browser, "_list");
        var panel = Get(browser, "Panel");
        Array Rows() => (Array)Get(list, "ItemsSource");
        string Name(int i) => (string)Get(Rows().GetValue(i)!, "Name");
        bool Ready(string target) => (string)Get(path, "Text") == target && !(bool)Get(browser, "Busy");
        await InvokeAsync(browser, "Navigate", "/navigation", false);
        Check(Ready("/navigation") && Rows().Length == 122, "Default includes hidden entries");
        await Task.Delay(200);
        FocusGroupControl(path);
        Set(path, "Text", "/draft");
        PostSetupKey(27, 1);
        await Until(() => Ready("/navigation") && (bool)Get(list, "IsEnabled"), "Escape restores the listed path");
        await InvokeAsync(browser, "Navigate", "/navigation/child/sub", false);
        FocusGroupControl(path);
        await FolderShortcutAsync(0x26, 0x48);
        await Until(() => Ready("/navigation/child"), "Alt+Up opens the parent");
        await CaptureElementAsync(panel, "sftp-parent-focus.png");
        bool CanTypePath() => Get(path, "FocusState").ToString() != "Unfocused" && !(bool)Get(path, "IsReadOnly");
        Check(CanTypePath(), "Alt+Up keeps focus in the address bar");
        await FolderShortcutAsync(0x25, 0x4b);
        await Until(() => Ready("/navigation/child/sub"), "Alt+Left returns to the previous folder");
        Check(CanTypePath(), "History navigation keeps address focus");
        // The first Back consumed the parent jump. The next Back must undo
        // the direct jump to child/sub, not navigate to its parent again.
        var pointer = Environment.GetEnvironmentVariable("SM_TEST_SFTP_POINTER") == "1";
        if (pointer)
        {
            await Task.Delay(200);
            await ClickPanelAsync(list, back: true);
        }
        else await FolderShortcutAsync(0x25, 0x4b);
        await Until(() => Ready("/navigation"), pointer ? "Mouse Back uses history" : "Repeated Alt+Left uses history");
        FocusGroupControl(path);
        var listing = Field(browser, "_folder");
        PostSetupKey(0x74, 0x3f);
        await Until(() => Field(browser, "_folder") != listing && Ready("/navigation"), "F5 re-reads the folder from the address bar");
        Check(CanTypePath(), "The address bar stays editable after refresh");
        async Task ToggleHidden(int expected)
        {
            FocusGroupControl(Field(browser, "_parent"));
            PostSetupKey(0x5d, 0x5d);
            var menu = await WaitForMenuAsync(list, "File menu with hidden files switch");
            var option = Named(menu, "SftpShowHidden");
            Call(Activator.CreateInstance(Xaml("Automation.Peers.ToggleMenuFlyoutItemAutomationPeer"), option)!, "Toggle");
            if (OpenMenu(list) is not null) PostSetupKey(27, 1);
            await Until(() => Rows().Length == expected && OpenMenu(list) is null, "Toggle dotfiles without reloading");
        }
        await ToggleHidden(121);
        Check(Name(1) == "uart.000.log", "Hidden file excluded from selection");
        await ToggleHidden(122);
        Check(Name(1) == ".env", "Dotfile visible again");
        async Task Rename(int index, string stem)
        {
            Set(list, "SelectedIndex", index);
            await Until(() => Call(list, "ContainerFromIndex", index) is not null, "Rename target realized");
            FocusGroupControl(Call(list, "ContainerFromIndex", index)!);
            PostSetupKey(0x71, 0x3c);
            await Until(() => (bool)Get(tab, "HasDialog"), "F2 opens rename");
            await Task.Delay(400);
            var dialog = Dialog(serial);
            var input = Named(dialog, "RemoteName");
            Check((string)Get(input, "SelectedText") == stem, "Selected name: " + stem);
            if (index == 2) await CaptureElementAsync(Named(dialog, "BackgroundElement"), "sftp-rename.png");
            Call(dialog, "Hide");
            await Until(() => !(bool)Get(tab, "HasDialog"), "Rename cancelled");
        }
        await Rename(2, "uart.000");
        await Rename(1, ".env");
        Set(list, "SelectedIndex", 68);
        var selected = Rows().GetValue(68)!;
        var name = Name(68);
        Check(((string)Get(selected, "Details")).Contains(name) && ((string)Get(selected, "Details")).Contains("4 B"),
            "File tooltip includes full name and size");
        Call(list, "ScrollIntoView", selected, Enum.Parse(Xaml("Controls.ScrollIntoViewAlignment"), "Leading"));
        int Top() => (int)Get(Get(list, "ItemsPanelRoot"), "FirstVisibleIndex");
        await Until(() => Top() > 40, "Scrolled into a long directory");
        await Task.Delay(250);
        var top = Name(Top());
        var previous = Rows();
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "first.txt"), "insert");
        FocusGroupControl(Call(list, "ContainerFromIndex", 68)!);
        PostSetupKey(0x74, 0x3f);
        await Until(() => Rows() != previous && Rows().Length == 123 && Ready("/navigation"), "F5 received fresh listing");
        await Task.Delay(350);
        Check((int)Get(list, "SelectedIndex") == 69 && Name(69) == name && Name(Top()) == top,
            $"Refresh preserves selection and scroll anchor: {name} at {top}, found {Get(list,"SelectedIndex")} at {Name(Top())}");
        Call(list, "SelectRange", Activator.CreateInstance(Xaml("Data.ItemIndexRange"), 72, 2u)!);
        var selectedNames = ((Array)Call(browser, "Selection")!).Cast<object>().Select(e => (string)Get(e, "Name")).Order().ToArray();
        await InvokeAsync(browser, "Navigate", "/navigation", false);
        await Task.Delay(120);
        Check(selectedNames.Length == 3 && Name(Top()) == top && ((Array)Call(browser, "Selection")!).Cast<object>()
            .Select(e => (string)Get(e, "Name")).Order().SequenceEqual(selectedNames),
            "Refreshing an unchanged directory keeps disjoint ranges and scroll position");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, name), "changed contents");
        await InvokeAsync(browser, "Navigate", "/navigation", false);
        var remaining = ((Array)Call(browser, "Selection")!).Cast<object>().Select(e => (string)Get(e, "Name")).Order();
        Check(remaining.SequenceEqual(selectedNames.Where(n => n != name)), "Only the replaced file loses selection");
        await InvokeAsync(browser, "Navigate", "/", false);
        folder.MoveTo(Path.Combine(root, "navigation-done"));
        await InvokeAsync(browser, "Navigate", "/", false);
        Press(Named(panel, "SftpHide"));
        var terminal = Get(Field(tab, "_terminal"), "View");
        var web = Get(terminal, "CoreWebView2");
        await Task.Delay(300);
        Check(await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", "document.hasFocus() && document.activeElement === terminal.textarea")! == "true",
            "Closing the file panel restores console focus");
        Press(Field(tab, "_files"));
        await Task.Delay(250);
    }
}

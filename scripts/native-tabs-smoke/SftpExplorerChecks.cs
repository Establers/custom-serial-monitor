using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;

public static partial class StartupHook
{
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int state);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, int flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint info);

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    // Inject mouse movement, since moving only the cursor does not start a WinUI drag.
    private static void MoveMouse(int x, int y) => mouse_event(0x8001,
        (uint)((x * 65536 + 32768) / GetSystemMetrics(0)),
        (uint)((y * 65536 + 32768) / GetSystemMetrics(1)), 0, 0);

    private static async Task CheckExplorerAsync(object tab, string root, string explorer)
    {
        var remote = Path.Combine(root, "files", "device");
        var local = Path.Combine(root, "Explorer-test");
        foreach (var folder in new[] { "config", "firmware", "logs" }) Directory.CreateDirectory(Path.Combine(remote, folder));
        foreach (var file in new[] { "adc.log", "boot.log", "uart.log", "firmware/board.bin" })
            File.WriteAllBytes(Path.Combine(remote, file), System.Security.Cryptography.RandomNumberGenerator.GetBytes(131071));
        var collision = Path.Combine(remote, "config/uart.log");
        File.WriteAllText(collision, "keep");
        using var json = JsonDocument.Parse(explorer);
        var info = json.RootElement;
        var shell = (nint)info.GetProperty("handle").GetInt64();
        var upload = new Point(info.GetProperty("x").GetInt32(), info.GetProperty("y").GetInt32());
        var download = new Point(1700, 586);
        var app = Process.GetCurrentProcess().MainWindowHandle;
        ShowWindow(app, 9);
        Check(app != 0 && SetWindowPos(app, 0, 0, 0, 1100, 900, 0), "Test app placed beside Explorer");
        Press(Field(tab, "_files"));
        await Until(() => Field(tab, "_browser") is { } b && Field(b, "_folder") is not null, "Remote files ready");
        var browser = Field(tab, "_browser");
        var panel = Get(browser, "Panel");
        Set(panel, "Height", 412d);
        var list = Field(browser, "_list");
        await InvokeAsync(browser, "Navigate", "/device", false);
        await Task.Delay(600);
        int Index(string name) => Array.FindIndex(((Array)Get(list, "ItemsSource")).Cast<object>().ToArray(),
            row => (string)Get(row, "Name") == name);
        object Row(string name) => Call(list, "ContainerFromIndex", Index(name))!;
        Point At(object element)
        {
            var point = (Windows.Foundation.Point)Call(Call(element, "TransformToVisual", (object?)null)!,
                "TransformPoint", new Windows.Foundation.Point(Math.Min(65, (double)Get(element, "ActualWidth") / 2),
                    (double)Get(element, "ActualHeight") / 2))!;
            var scale = (double)Get(Get(element, "XamlRoot"), "RasterizationScale");
            var value = new Point((int)(point.X * scale), (int)(point.Y * scale));
            if (!ClientToScreen(app, ref value)) throw new InvalidOperationException("No app coordinates");
            return value;
        }
        static bool Same(string a, string b)
        {
            try { return File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b)); }
            catch (IOException) { return false; }
        }
        bool Ready() => !(bool)Get(browser, "Busy") && Field(browser, "_drag") is null;
        static bool Inside(Point point, nint window) => GetAncestor(WindowFromPoint(point), 2) == window;
        async Task Drag(Point from, Point to, object? target = null, string? capture = null, bool cancel = false)
        {
            var first = from == upload ? shell : app;
            var last = to == download ? shell : app;
            await Until(() => Inside(from, first) && Inside(to, last), $"Drag endpoints visible {from} to {to}");
            MoveMouse(from.X, from.Y);
            await Task.Delay(180);
            GetCursorPos(out var start);
            Check(Inside(from, first) && start == from, $"Cursor at drag source {start}");
            mouse_event(2, 0, 0, 0, 0);
            try
            {
                await Task.Delay(130);
                var previous = from;
                for (var i = 1; i <= 25; i++)
                {
                    if (!GetCursorPos(out var current) || current != previous)
                        throw new InvalidOperationException("Mouse moved outside the test gesture");
                    previous = new Point(from.X + (to.X - from.X) * i / 25, from.Y + (to.Y - from.Y) * i / 25);
                    MoveMouse(previous.X, previous.Y);
                    await Task.Delay(20);
                }
                await Task.Delay(350);
                Check(ReferenceEquals(Field(browser, "_dropTarget"), target), "Only the intended drop target is highlighted");
                if (target is not null && target != Field(browser, "_parent"))
                    Check((double)Get(Named(target, "DropTint"), "Opacity") > 0, "Folder highlight rendered");
                if (first == app) Check(Field(browser, "_drag") is not null, "Native SFTP drag in progress");
                if (cancel)
                {
                    Check(GetForegroundWindow() == app, "Test app owns Escape input");
                    keybd_event(0x1b, 1, 0, 0);
                    try { await Task.Delay(120); }
                    finally { keybd_event(0x1b, 1, 2, 0); }
                    await Until(Ready, "Escape cancels drag before release");
                }
                if (capture is not null) await CaptureElementAsync(panel, capture);
                Check(GetCursorPos(out var end) && end == to && Inside(to, last), "Cursor over destination");
            }
            catch
            {
                // Release over our own panel on interruption, never over another application.
                if (Inside(from, first)) MoveMouse(from.X, from.Y);
                throw;
            }
            finally { mouse_event(4, 0, 0, 0, 0); }
            await Task.Delay(600);
            await Until(Ready, "Drag completed");
            Check(Field(browser, "_dropTarget") is null, "Highlight cleared");
        }
        GetCursorPos(out var original);
        try
        {
            // Keep only our disposable windows above the desktop while injecting input.
            Check(SetWindowPos(shell, -1, 1110, 0, 800, 900, 0) && SetWindowPos(app, -1, 0, 0, 1100, 900, 0),
                "Open both fixture windows together");
            await CaptureElementAsync(panel, "sftp-drop-before.png");
            await Drag(upload, At(Row("logs")), Row("logs"), "sftp-drop-upload.png");
            var bundle = Path.Combine(remote, "logs/upload-bundle");
            Check(Directory.Exists(Path.Combine(bundle, "empty")) &&
                Same(Path.Combine(local, "upload-bundle/sub/adc.log"), Path.Combine(bundle, "sub/adc.log")) &&
                !Directory.Exists(Path.Combine(remote, "upload-bundle")), "Explorer folder uploaded to hovered logs with empty folder and exact contents");
            await Drag(At(Row("uart.log")), download);
            var uart = Path.Combine(remote, "uart.log");
            var received = Path.Combine(local, "uart.log");
            await Until(() => Same(uart, received), "Explorer received single file intact and remote original kept");

            void Select(string name, uint count)
            {
                Set(list, "SelectedIndex", -1);
                Call(list, "SelectRange", Activator.CreateInstance(Xaml("Data.ItemIndexRange"), Index(name), count)!);
            }
            Select("adc.log", 2);
            var first = File.ReadAllBytes(Path.Combine(remote, "adc.log"));
            var second = File.ReadAllBytes(Path.Combine(remote, "boot.log"));
            await Drag(At(Row("adc.log")), At(Row("config")), Row("config"), "sftp-drop-move.png");
            foreach (var (name, data) in new[] { ("adc.log", first), ("boot.log", second) })
                Check(File.ReadAllBytes(Path.Combine(remote, "config", name)).SequenceEqual(data) &&
                    !File.Exists(Path.Combine(remote, name)), "Moved " + name + " intact");

            Select("firmware", 1);
            Call(list, "SelectRange", Activator.CreateInstance(Xaml("Data.ItemIndexRange"), Index("uart.log"), 1u)!);
            // Avoid a shell overwrite dialog when exercising the mixed batch.
            File.Move(received, Path.Combine(local, "first.log"));
            await Drag(At(Row("firmware")), download);
            await Until(() => Same(Path.Combine(remote, "firmware/board.bin"), Path.Combine(local, "firmware/board.bin"))
                && Same(uart, received), "Explorer received mixed file and folder intact");

            Set(list, "SelectedIndex", -1);
            await Drag(At(Row("uart.log")), At(Row("config")), Row("config"));
            Check(File.ReadAllText(collision) == "keep" && Same(uart, received) &&
                ((string)Get(Field(browser, "_message"), "Text")).Contains("Already exists"), "Move refuses existing name");
            var parent = Field(browser, "_parent");
            await Drag(At(Row("uart.log")), At(parent), parent, "sftp-drop-parent.png");
            Check(!File.Exists(uart) && Same(Path.Combine(root, "files/uart.log"), received), "Parent arrow moves up one level");
            await Drag(At(Row("firmware")), At(Row("config")), Row("config"));
            Check(Same(Path.Combine(remote, "config/firmware/board.bin"), Path.Combine(local, "firmware/board.bin"))
                && !Directory.Exists(Path.Combine(remote, "firmware")), "Moved remote directory intact");
            await InvokeAsync(browser, "Navigate", "/device/config", false);
            await Task.Delay(250);
            await Drag(At(Row("adc.log")), At(Row("firmware")), Row("firmware"), cancel: true);
            Check(!File.Exists(Path.Combine(remote, "config/firmware/adc.log")) &&
                File.ReadAllBytes(Path.Combine(remote, "config/adc.log")).SequenceEqual(first), "Escape leaves source intact");
        }
        finally
        {
            SetWindowPos(shell, -2, 0, 0, 0, 0, 0x13);
            SetWindowPos(app, -2, 0, 0, 0, 0, 0x13);
            SetCursorPos(original.X, original.Y);
        }
    }
}

using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Imaging;

public static partial class StartupHook
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMoving(nint hwnd, uint message, nint wParam, ref Rectangle rect);

    // Exercise the window's native move loop notifications without moving the user's mouse.
    private static async Task CheckWindowMoveAsync(object host, SoakTab tab)
    {
        var hwnd = Process.GetCurrentProcess().MainWindowHandle;
        GetWindowThreadProcessId(hwnd, out var pid);
        Check(hwnd != 0 && pid == Environment.ProcessId, "Move only the test window");
        var app = Get(host, "AppWindow");
        var start = (PointInt32)Get(app, "Position");
        var size = (SizeInt32)Get(app, "Size");
        var origin = new Point();
        Check(ClientToScreen(hwnd, ref origin), "Read initial client position");
        var changes = new List<int>();
        void Changed(object sender, object args)
        {
            if ((bool)Get(args, "DidPositionChange"))
                changes.Add(((PointInt32)Get(sender, "Position")).X);
        }
        var changed = app.GetType().GetEvent("Changed")!;
        Action<object, object> handler = Changed;
        var listener = Delegate.CreateDelegate(changed.EventHandlerType!, handler.Target, handler.Method);
        changed.AddEventHandler(app, listener);
        const uint moveOnly = 0x15; // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        void Move(int dx, int grow = 0)
        {
            var x = start.X + dx;
            var rect = new Rectangle(x, start.Y, x + size.Width + grow, start.Y + size.Height);
            SendMoving(hwnd, 0x0216, 0, ref rect); // WM_MOVING expects left, top, right, bottom.
            Check(SetWindowPos(hwnd, 0, x, start.Y, size.Width + grow, size.Height,
                grow == 0 ? moveOnly : 0x14), "Moved test window");
            var actual = new Point();
            Check(ClientToScreen(hwnd, ref actual) && actual.X == origin.X + dx, "Window follows each move");
        }
        try
        {
            var before = tab.Generated;
            var writes = Number(tab.Model, "XtermAppendBatchCount");
            SendMessage(hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
            try
            {
                for (var i = 1; i <= 12; i++)
                {
                    Move(i);
                    await Task.Delay(15);
                }
                var client = (SizeInt32)Get(app, "ClientSize");
                var area = new Rectangle(0, 0, client.Width, Math.Min(260, client.Height));
                var pixels = await Task.Run(() => CaptureTerminalPixels(hwnd, area));
                await WritePixelsAsync("window-move.png", pixels, area.Width, area.Height, BitmapAlphaMode.Ignore);
                Check(tab.Generated > before && Number(tab.Model, "XtermAppendBatchCount") > writes,
                    "Live RX and terminal writes continue throughout the move");
                Check(changes.Count == 0, $"Intermediate position notifications coalesced ({changes.Count}/12)");
            }
            finally { SendMessage(hwnd, 0x0232, 0, 0); } // WM_EXITSIZEMOVE
            await Until(() => changes.Count == 1 && changes[0] == start.X + 12, "WinUI receives the final position once");
            CheckTabTitleBar(host, hwnd);
            SendMessage(hwnd, 0x0231, 0, 0);
            try
            {
                Move(6);
                Move(0); // Escape restores the original rectangle.
                SendMessage(hwnd, 0x001F, 0, 0); // WM_CANCELMODE
                Check(changes[^1] == start.X, "Canceled move reports the restored position");
            }
            finally { SendMessage(hwnd, 0x0232, 0, 0); }
            SendMessage(hwnd, 0x0231, 0, 0);
            try
            {
                Move(4);
                Move(8, grow: 12);
                Check(changes[^1] == start.X + 8 && ((SizeInt32)Get(app, "Size")).Width == size.Width + 12,
                    "A simultaneous resize reaches WinUI immediately");
            }
            finally { SendMessage(hwnd, 0x0232, 0, 0); }
            Check(changes[^1] == start.X + 8, "An older move cannot replace the resized position");
            Check(SetWindowPos(hwnd, 0, start.X + 1, start.Y, 0, 0, moveOnly), "Move outside drag");
            await Until(() => changes[^1] == start.X + 1, "Normal position notifications resume");
        }
        finally
        {
            changed.RemoveEventHandler(app, listener);
            SetWindowPos(hwnd, 0, start.X, start.Y, size.Width, size.Height, 0x14);
        }
    }
}

using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

public static partial class StartupHook
{
    private static async Task CheckTerminalFramesAsync(object host, object page, object button, nint app, string layout)
    {
        var web = Field(page, "XtermLogWebView");
        var core = Get(web, "CoreWebView2");
        var model = Field(page, "_viewModel");
        var theme = Get(model, "SelectedAppTheme");
        bool Open() => ShownInRow(Field(page, "InspectorPanel"));
        Check(Open() && (bool)Get(model, "IsConnected") && (string)Get(model, "SelectedActualPortName") == "MOCK",
            "Sample a connected MOCK terminal with tools open");
        GetWindowThreadProcessId(app, out var pid);
        Check(pid == Environment.ProcessId, "Capture only the disposable app window");
        try
        {
            foreach (var mode in new[] { "Light", "Dark" })
            {
                Set(model, "SelectedAppTheme", Enum.Parse(theme.GetType(), mode));
                await Task.Delay(600);
                var scale = (double)Get(Get(web, "XamlRoot"), "RasterizationScale");
                var origin = (Windows.Foundation.Point)Call(Call(web, "TransformToVisual", Field(host, "_layout"))!,
                    "TransformPoint", new Windows.Foundation.Point())!;
                int Pixels(double value) => (int)Math.Round(value * scale);
                // Stay inside the text area, away from chrome, scrollbars and the caret.
                var area = new Rectangle(Pixels(origin.X + 6), Pixels(origin.Y + 3),
                    Pixels(Math.Min(360, (double)Get(web, "ActualWidth") - 24)), Pixels(80));
                Check((double)Get(web, "ActualHeight") > 90 && area.Width > 0 && area.X >= 0 && area.Y >= 0,
                    "Log sample fits the smaller viewport");
                var sampledOpening = false;
                var sampledClosing = false;
                foreach (var delay in new[] { 12, 32, 56, 80 })
                foreach (var open in new[] { false, true })
                {
                    var file = $"{layout}-{mode}-{(open ? "open" : "close")}-{delay}.png";
                    var clock = Stopwatch.StartNew();
                    Press(button);
                    for (var step = 0; step < 100 && Open() != open; step++) await Task.Delay(2);
                    Check(Open() == open, "Tool button changed state for " + file);
                    await Task.Delay(delay);
                    var pixels = await Task.Run(() => CaptureTerminalPixels(app, area));
                    var elapsed = clock.ElapsedMilliseconds;
                    // A slow machine must not pass by sampling only after the old 110 ms overlay.
                    if (elapsed < 110)
                    {
                        if (open) sampledOpening = true;
                        else sampledClosing = true;
                    }
                    await WritePixelsAsync(file, pixels, area.Width, area.Height, BitmapAlphaMode.Ignore);
                    // A uniform white frame must also fail in dark mode and vice versa.
                    var dark = 0;
                    var light = 0;
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        var sum = pixels[i] + pixels[i + 1] + pixels[i + 2];
                        if (sum < 300) dark++;
                        if (sum > 510) light++;
                    }
                    var minimum = area.Width * area.Height / 100;
                    Check(dark >= minimum && light >= minimum,
                        $"{file} at {elapsed} ms: {dark} dark and {light} light pixels, require {minimum} of each");
                    await Task.Delay(150);
                }
                Check(sampledOpening && sampledClosing, $"{layout} {mode} needs both transitions sampled within 110 ms");
                Check(ReferenceEquals(core, Get(web, "CoreWebView2")) && (bool)Get(model, "IsConnected"),
                    $"The {layout} {mode} terminal and connection survived eight transitions");
            }
        }
        finally { Set(model, "SelectedAppTheme", theme); }
    }

    // RenderTargetBitmap omits WebView2. PrintWindow samples the composited client
    // including the terminal and anything covering it, without capturing the desktop.
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info,
        uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);

    private static byte[] CaptureTerminalPixels(nint app, Rectangle area)
    {
        var dc = CreateCompatibleDC(0);
        if (dc == 0) throw new InvalidOperationException("Could not create the window capture DC");
        nint bitmap = 0, previous = 0;
        try
        {
            var info = new BitmapInfoHeader
            {
                Size = 40, Width = area.Right, Height = -area.Bottom, Planes = 1, BitCount = 32
            };
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
            if (bitmap == 0 || bits == 0) throw new InvalidOperationException("Could not create the capture bitmap");
            previous = SelectObject(dc, bitmap);
            if (previous == 0 || !PrintWindow(app, dc, 3)) // PW_CLIENTONLY | PW_RENDERFULLCONTENT
                throw new InvalidOperationException("Could not capture the terminal");
            var stride = area.Width * 4;
            var pixels = new byte[stride * area.Height];
            for (var y = 0; y < area.Height; y++)
                Marshal.Copy(bits + ((area.Y + y) * info.Width + area.X) * 4, pixels, y * stride, stride);
            return pixels;
        }
        finally
        {
            if (previous != 0) SelectObject(dc, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }
}

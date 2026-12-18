using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace SerialMonitor.WinUI;

// Capture the selected row or batch count at the current DPI. The shell moves
// this image across windows without keeping a XAML popup or a file handle.
internal sealed class ShellDragImage(int width, int height, byte[] pixels)
{
    internal static async Task<ShellDragImage?> CaptureAsync(FrameworkElement row)
    {
        try
        {
            var image = new RenderTargetBitmap();
            await image.RenderAsync(row);
            var buffer = await image.GetPixelsAsync();
            if (buffer.Length == 0) return null;
            var bytes = new byte[buffer.Length];
            using var reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(bytes);
            // RenderTargetBitmap is premultiplied. Flatten translucent selection
            // colors onto the panel color before the shell applies drag opacity.
            var background = row.ActualTheme == ElementTheme.Dark ? 48 : 248;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                var fill = (255 - bytes[i + 3]) * background / 255;
                for (var c = i; c < i + 3; c++) bytes[c] = (byte)Math.Min(255, bytes[c] + fill);
                bytes[i + 3] = 255;
            }
            return new(image.PixelWidth, image.PixelHeight, bytes);
        }
        catch (COMException) { return null; } // A recycled row may already have left the tree.
    }

    internal void Attach(IDataObject data)
    {
        var image = new DragImage
        {
            Width = width, Height = height, OffsetX = 12, OffsetY = height / 2,
            Bitmap = CreateBitmap(width, height, 1, 32, pixels), ColorKey = uint.MaxValue
        };
        if (image.Bitmap == 0) return;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0"))!;
            var helper = (IDragSourceHelper2)Activator.CreateInstance(type)!;
            try
            {
                helper.SetFlags(1); // DSH_ALLOWDROPDESCRIPTIONTEXT: Explorer names the destination.
                helper.InitializeFromBitmap(ref image, data);
                image.Bitmap = 0; // The helper owns the bitmap on success.
            }
            finally { Marshal.ReleaseComObject(helper); }
        }
        catch (COMException) { } // The copy still works without a preview.
        finally { if (image.Bitmap != 0) DeleteObject(image.Bitmap); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragImage
    {
        public int Width, Height, OffsetX, OffsetY;
        public nint Bitmap;
        public uint ColorKey;
    }

    [ComImport, Guid("83E07D0D-0C5F-4163-BF1A-60B274051E40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper2
    {
        void InitializeFromBitmap(ref DragImage image, IDataObject data);
        void InitializeFromWindow(nint window, nint point, IDataObject data);
        void SetFlags(uint flags);
    }

    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] pixels);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint bitmap);
}

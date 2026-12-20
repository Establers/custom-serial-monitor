using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    private static async Task CaptureElementAsync(object element, string fileName)
    {
        await Until(() => (double)Get(element, "ActualHeight") > 0, fileName + " laid out");
        await Task.Delay(400);
        var bitmap = Activator.CreateInstance(Xaml("Media.Imaging.RenderTargetBitmap"))!;
        await (IAsyncAction)Call(bitmap, "RenderAsync", element)!;
        var buffer = await (IAsyncOperation<IBuffer>)Call(bitmap, "GetPixelsAsync")!;
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        Check(pixels.Length > 0 && pixels.Max() > pixels.Min(), fileName + " rendered");
        await WritePixelsAsync(fileName, pixels, (int)Get(bitmap, "PixelWidth"), (int)Get(bitmap, "PixelHeight"),
            BitmapAlphaMode.Premultiplied);
    }

    private static async Task WritePixelsAsync(string fileName, byte[] pixels, int width, int height, BitmapAlphaMode alpha)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        await WritePngAsync(stream, fileName);
    }

    private static async Task WritePngAsync(InMemoryRandomAccessStream stream, string fileName)
    {
        stream.Seek(0);
        using var encoded = new DataReader(stream);
        await encoded.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size];
        encoded.ReadBytes(png);
        await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(Output)!, fileName), png);
    }
}

using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    // Exercise the app's own footer on the dispatcher. No SSH connection, desktop
    // screenshots, or files from the user's profile are involved.
    private static async Task CheckSftpProgressAsync(object host)
    {
        var profileType = Type.GetType("SerialMonitor.Ssh.SshProfile, SerialMonitor.Ssh", true)!;
        var profile = Activator.CreateInstance(profileType, "Board", "board.invalid", 22, "test", null)!;
        Call(host, "OpenSsh", profile, null);
        var ssh = Field(host, "_active");
        var browserType = host.GetType().Assembly.GetType("SerialMonitor.WinUI.RemoteFileBrowser", true)!;
        var browser = Activator.CreateInstance(browserType, Members, null, [host, ssh, null], null)!;
        var footer = Get(browser, "Footer");
        var bar = Field(browser, "_progress");
        var speed = Field(browser, "_speed");
        var label = Field(browser, "_message");
        Set(footer, "Width", 960d);
        Set(footer, "VerticalAlignment", Enum.Parse(Xaml("VerticalAlignment"), "Center"));
        Set(ssh, "Content", footer);
        using var operation = new CancellationTokenSource();
        browserType.GetField("_operation", Members)!.SetValue(browser, operation);
        Set(browser, "Transferring", true);
        Call(browser, "UpdateButtons");
        var progressType = profileType.Assembly.GetType("SerialMonitor.Ssh.TransferProgress", true)!;
        var stageType = profileType.Assembly.GetType("SerialMonitor.Ssh.TransferStage");
        const long size = 100 * 1024 * 1024;
        const double rate = 8 * 1024 * 1024;
        const string name = "device-log.bin";
        // The same probe can run against a pre-stage build for a visual baseline.
        if (stageType is null)
        {
            var legacy = (Delegate)Call(browser, "BeginFile", "↓ " + name, operation.Token)!;
            legacy.DynamicInvoke(Activator.CreateInstance(progressType, size, size, rate));
            await Until(() => (double)Get(bar, "Value") == 100, "Legacy transfer counter");
            await CaptureFooterAsync(footer);
            return;
        }

        Delegate Begin() => (Delegate)Call(browser, "BeginFile", name, false, operation.Token)!;
        object Sample(string stage, long bytes) => Activator.CreateInstance(progressType,
            bytes, size, rate, Enum.Parse(stageType, stage))!;
        var report = Begin();
        report.DynamicInvoke(Sample("Transferring", size));
        await Until(() => ((string)Get(speed, "Text")).Length > 0, "Transfer counter visible");
        Check((double)Get(bar, "Value") < 100 && !((string)Get(speed, "Text")).Contains("100%"),
            "Copying all bytes does not complete a download");
        var transferring = (string)Get(label, "Text");
        report.DynamicInvoke(Sample("VerifyingRemote", size * 42 / 100));
        await Until(() => (double)Get(bar, "Value") == 42, "Remote verification has its own progress");
        Check((string)Get(label, "Text") != transferring && ((string)Get(label, "Text")).Contains(name)
            && ((string)Get(speed, "Text")).Contains("42%"), "Stage, file and verification percentage visible");
        Check((bool)Get(Field(browser, "_cancel"), "IsEnabled"), "Verification remains cancellable");
        await CaptureFooterAsync(footer);
        var remote = (string)Get(label, "Text");
        report.DynamicInvoke(Sample("VerifyingLocal", size / 2));
        await Until(() => (double)Get(bar, "Value") == 50 && (string)Get(label, "Text") != remote,
            "Local verification is distinct");
        report.DynamicInvoke(Sample("Saving", 0));
        await Until(() => (bool)Get(bar, "IsIndeterminate") && (string)Get(speed, "Text") == "", "Saving has no percentage");
        report.DynamicInvoke(Sample("Completed", size));
        await Until(() => (double)Get(bar, "Value") == 100 && (string)Get(speed, "Text") == "100%", "Published file complete");
        var next = Begin();
        next.DynamicInvoke(Sample("Transferring", size / 4));
        report.DynamicInvoke(Sample("Completed", size));
        await Task.Delay(200);
        Check((double)Get(bar, "Value") == 25, "Late completion cannot overwrite the next file with the same name");
    }

    private static async Task CaptureFooterAsync(object footer)
    {
        await Until(() => (double)Get(footer, "ActualHeight") > 0, "Footer laid out");
        await Task.Delay(400);
        var bitmap = Activator.CreateInstance(Xaml("Media.Imaging.RenderTargetBitmap"))!;
        await (IAsyncAction)Call(bitmap, "RenderAsync", footer)!;
        var buffer = await (IAsyncOperation<IBuffer>)Call(bitmap, "GetPixelsAsync")!;
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        Check(pixels.Length > 0 && pixels.Max() > pixels.Min(), "Footer rendered");
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)(int)Get(bitmap, "PixelWidth"), (uint)(int)Get(bitmap, "PixelHeight"), 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var encoded = new DataReader(stream);
        await encoded.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size];
        encoded.ReadBytes(png);
        await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(Output)!, "sftp-progress.png"), png);
    }
}

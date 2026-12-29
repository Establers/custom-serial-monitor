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
            await CaptureElementAsync(footer, "sftp-progress.png");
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
        await CaptureElementAsync(footer, "sftp-progress.png");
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

        var font = (double)Get(Field(ssh, "_connect"), "FontSize");
        Check((double)Get(Field(ssh, "_commands"), "FontSize") == font && (double)Get(label, "FontSize") == font &&
            (double)Get(speed, "FontSize") == font, "Transfer text matches Reconnect and Quick commands");
        (double Left, double Width) BarBounds()
        {
            Call(footer, "UpdateLayout");
            var point = (Windows.Foundation.Point)Call(Call(bar, "TransformToVisual", footer)!,
                "TransformPoint", new Windows.Foundation.Point())!;
            return (point.X, (double)Get(bar, "ActualWidth"));
        }
        var bounds = BarBounds();
        var longName = (Delegate)Call(browser, "BeginFile", new string('W', 190) + ".dat", false, operation.Token)!;
        longName.DynamicInvoke(Activator.CreateInstance(progressType, 5L, 10L, 900d, Enum.Parse(stageType, "Transferring")));
        await Until(() => (double)Get(bar, "Value") == 50, "Long file name received");
        Check(bounds.Width > 0 && bounds == BarBounds() && (bool)Get(label, "IsTextTrimmed"),
            "Long names and short counters leave both ends of the bar fixed");
        await CaptureElementAsync(footer, "sftp-progress-long.png");

        var batch = (Delegate)Call(browser, "BatchProgress", false, operation.Token)!;
        var sample = Sample("DownloadingBatch", size * 42 / 100);
        Set(sample, "ProcessedItems", 840);
        Set(sample, "TotalItems", 2000);
        batch.DynamicInvoke("device-logs", sample);
        await Until(() => (double)Get(bar, "Value") == 42 && ((string)Get(label, "Text")).Contains("device-logs"),
            "Folder name and overall percentage are visible");
        Check(((string)Get(speed, "Text")).Contains("840") && bounds == BarBounds(),
            "Batch counter and single-file counter occupy the same slot");
        await CaptureElementAsync(footer, "sftp-progress-batch.png");
        Set(footer, "Width", 420d);
        Check(BarBounds().Width > 60 && (double)Get(Field(browser, "_cancel"), "ActualWidth") > 0,
            "Bar and cancel button remain available in a narrow SSH group");
        await Until(() => ((string)Get(speed, "Text")).Contains("840/2000") && !(bool)Get(speed, "IsTextTrimmed"),
            "Narrow groups keep the complete item count");
        await CaptureElementAsync(footer, "sftp-progress-narrow.png");
        Set(footer, "Width", 960d);
        var upload = (Delegate)Call(browser, "BatchProgress", true, operation.Token)!;
        var sent = Sample("UploadingBatch", size * 60 / 100);
        Set(sent, "ProcessedItems", 1200);
        Set(sent, "TotalItems", 2000);
        upload.DynamicInvoke("device-logs", sent);
        await Until(() => (double)Get(bar, "Value") == 60 && ((string)Get(label, "Text")).Contains("↑ device-logs"),
            "Folder upload keeps the selected folder name and upload direction");
        await Until(() => ((string)Get(speed, "Text")).Contains($"{1200:N0} / {2000:N0}") && BarBounds() == bounds,
            "Uploads use the same fixed bar and aggregate counters as downloads");
        await CaptureElementAsync(footer, "sftp-progress-upload.png");
        if (Environment.GetEnvironmentVariable("SM_TEST_SFTP_PICKER") == "1")
            await CheckSftpFolderPickerAsync(browserType.Assembly);
    }
}

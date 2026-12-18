using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    private static async Task CaptureSshToolsAsync(object tab, object browser, object serial)
    {
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
        var format = Enum.Parse(capture.GetParameters()[0].ParameterType, "Png");
        async Task<string> Script(string js) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", js)!;
        var bar = Get(Get(Field(tab, "_connect"), "Parent"), "Parent");
        var files = Field(browser, "_list");
        Call(files, "SelectAll");
        Check(((Array)Call(browser, "Selection")!).Length == 2, "Extended selection includes files and folders");
        await CaptureElementAsync(bar, "ssh-tools.png");
        await CaptureElementAsync(Get(browser, "Panel"), "sftp.png");
        Set(Field(browser, "_filter"), "Text", "JSON");
        await Until(() => ((Array)Get(files, "ItemsSource")).Length == 1, "File name filter");
        Set(Field(browser, "_filter"), "Text", "");
        await CheckTransfersAsync(browser, files, serial);
        await Task.Delay(250);
        await Script(@"terminal.reset();terminal.write('root@board:~# journalctl -u sensor -n 5\r\n' +
            '14:26:00 INFO  sensor service started\r\n14:26:01 WARN  i2c retry\r\n' +
            '14:26:03 ERROR sensor timeout\r\n14:26:04 DEBUG bus reset\r\n14:26:05 OK    sensor ready\r\nroot@board:~# ')");
        Press(Field(tab, "_find"));
        await Task.Delay(250);
        Check(await Script("!document.getElementById('find').hidden") == "true", "Toolbar opens terminal search");
        await Script("document.getElementById('query').value='sensor';document.getElementById('query').dispatchEvent(new Event('input'))");
        await Task.Delay(200);
        Check(await Script("terminal.getSelection() === 'sensor'") == "true", "Matched terminal output");
        using var stream = new InMemoryRandomAccessStream();
        await (IAsyncAction)capture.Invoke(web, [format, stream])!;
        await WritePngAsync(stream, "ssh-sample.png");
        await Script("document.getElementById('close').click()");
        var originalSize = (int)Get(Field(serial, "_viewModel"), "XtermFontSize");
        Press(Field(Field(tab, "_host"), "_tabSettings"));
        await Until(() => (bool)Get(tab, "HasDialog"), "The selected SSH tab opens its settings from the shared gear");
        Check((bool)Get(tab, "HasDialog"), "SSH settings open: " + Get(tab, "Status"));
        await Task.Delay(450);
        var dialog = Dialog(serial);
        Set(Named(dialog, "SshSize"), "SelectedIndex", 7);
        Set(Named(dialog, "SshAuto"), "IsChecked", true);
        Set(Named(dialog, "SshRetryInterval"), "SelectedIndex", 0);
        await CaptureElementAsync(Named(dialog, "BackgroundElement"), "ssh-settings.png");
        Confirm(dialog);
        await Until(() => (int)Get(Get(Field(tab, "_host"), "SshSettings"), "Size") == 17, "Saved SSH settings in host");
        await Task.Delay(350);
        Check(await Script("terminal.options.fontSize === 17") == "true" &&
            (int)Get(Field(serial, "_viewModel"), "XtermFontSize") == originalSize, "SSH size independent of serial settings");
    }

    private static async Task CheckTransfersAsync(object browser, object files, object serial)
    {
        string root = Environment.GetEnvironmentVariable("SM_TEST_SSH_ROOT")!;
        string remote = Path.Combine(root, "files");
        var source = Directory.CreateDirectory(Path.Combine(root, "board-data"));
        source.CreateSubdirectory("empty");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "adc.log"), "sample");
        await InvokeAsync(browser, "UploadAsync", (object)new[] { source.FullName });
        Check(Directory.Exists(Path.Combine(remote, "board-data", "empty")), "Folder upload includes empty directory");
        var sort = Field(browser, "_sort").GetType();
        Call(browser, "SetSort", Enum.Parse(sort, "Name"), true);
        string Name(int index) => (string)Get(((Array)Get(files, "ItemsSource")).GetValue(index)!, "Name");
        Check(Name(0) == "logs" && Name(1) == "board-data", "Descending sort with folders first");
        Set(files, "SelectedIndex", 1);
        // Use an isolated DataPackageView. Never change the system clipboard.
        async Task<object> ClipboardView(bool move)
        {
            var package = InvokeAsync(browser, "PrepareClipboardAsync", Call(browser, "Selection"), move);
            await package;
            return Call(Get(package, "Result"), "GetView")!;
        }
        var clipboard = await ClipboardView(false);
        await InvokeAsync(browser, "Navigate", "/logs", false);
        await InvokeAsync(browser, "PasteFromAsync", clipboard);
        var copy = Path.Combine(remote, "logs", "board-data");
        Check(File.Exists(Path.Combine(copy, "adc.log")), "Remote clipboard copies folder into displayed directory");
        var create = InvokeAsync(browser, "NewFolderAsync");
        await Task.Delay(450);
        var dialog = Dialog(serial);
        Set(Named(dialog, "RemoteName"), "Text", "archive");
        await Until(() => (bool)Get(Named(dialog, "PrimaryButton"), "IsEnabled"), "Folder name accepted");
        Confirm(dialog);
        await create;
        Check(Directory.Exists(Path.Combine(remote, "logs", "archive")), "Create remote folder from dialog");
        Set(files, "SelectedIndex", 0);
        clipboard = await ClipboardView(true);
        await InvokeAsync(browser, "Navigate", "archive", false);
        await InvokeAsync(browser, "PasteFromAsync", clipboard);
        Check(!Directory.Exists(copy) && File.Exists(Path.Combine(remote, "logs", "archive", "board-data", "adc.log")),
            "Cut moves the folder");
        await InvokeAsync(browser, "Navigate", "/logs", false);
        Set(files, "SelectedIndex", 0);
        var remove = InvokeAsync(browser, "DeleteAsync", Call(browser, "Selection"));
        await Task.Delay(450);
        Check(Directory.Exists(Path.Combine(remote, "logs", "archive")), "No deletion before confirmation");
        Confirm(Dialog(serial));
        await remove;
        Check(!Directory.Exists(Path.Combine(remote, "logs", "archive")), "Confirmed recursive delete");
        await InvokeAsync(browser, "Navigate", "/", false);
        Call(files, "SelectAll");
        var local = Directory.CreateDirectory(Path.Combine(root, "received"));
        await InvokeAsync(browser, "DownloadAsync", Call(browser, "Selection"), local.FullName);
        Check(File.Exists(Path.Combine(local.FullName, "device.json")) &&
            await File.ReadAllTextAsync(Path.Combine(local.FullName, "board-data", "adc.log")) == "sample",
            "Batch download includes file and nested contents");
        Call(browser, "SetSort", Enum.Parse(sort, "Name"), false);
        Set(files, "SelectedIndex", 0);
        remove = InvokeAsync(browser, "DeleteAsync", Call(browser, "Selection"));
        await Task.Delay(450);
        Confirm(Dialog(serial));
        await remove;
        Check(Name(0) == "logs" && Name(1) == "device.json", "Sample directory restored");
    }
}

using System.Text;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    // Same local xterm page, settings bridge and bytes for both builds. No socket.
    private static async Task CaptureSshTerminalAsync(object host, bool current)
    {
        var type = Field(host, "_sshProfiles").GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var profile = Activator.CreateInstance(type, "Board", "board.invalid", 22, "test", null)!;
        Call(host, "OpenSsh", profile, null);
        var tab = Field(host, "_active");
        var terminal = Field(tab, "_terminal");
        var view = Get(terminal, "View");
        Set(view, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        Set(view, "Width", 740d);
        Set(view, "Height", 204d);
        await InvokeAsync(tab, "InitializeTerminalAsync");
        Call(tab, "ApplyAppearance");
        var web = Get(view, "CoreWebView2");
        var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
        var format = Enum.Parse(capture.GetParameters()[0].ParameterType, "Png");

        async Task SampleAsync(int session, string name, string output)
        {
            Call(terminal, "Post", new { type = "start", session });
            Call(terminal, "Post", new { type = "output", session, sequence = 1,
                bytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(output)) });
            await Task.Delay(400);
            var sample = await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                "terminal.buffer.active.getLine(0).translateToString(true)")!;
            Check(sample.Contains(output.Split('\r')[0]), name + " first row rendered");
            using var stream = new InMemoryRandomAccessStream();
            await (IAsyncAction)capture.Invoke(web, [format, stream])!;
            Check(stream.Size > 0, name + " WebView captured");
            await WritePngAsync(stream, name);
        }

        await SampleAsync(1, "ssh-plain.png", "Local SSH demo | Simulated commands only\r\n" +
            "Commands: status | log | echo <text> | help | exit\r\ndevice> test\r\n" +
            "Commands: status | log | echo <text> | help | exit\r\ndevice> ");
        await SampleAsync(2, "ssh-ansi.png", "root@board:~# systemctl status myapp\r\n" +
            "\u001b[32m●\u001b[0m myapp.service - Device Application\r\n" +
            "     Loaded: loaded (/etc/systemd/system/myapp.service; enabled)\r\n" +
            "     Active: \u001b[32mactive (running)\u001b[0m\r\n\r\nroot@board:~# ls\r\n" +
            "\u001b[94mconfig    logs\u001b[0m    app    config.json\r\nroot@board:~# ");
        if (current)
        {
            var matches = await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", """
                terminal.options.fontSize === 14 && terminal.options.fontFamily.includes("JetBrains Mono Bundled") &&
                document.fonts.check('14px "JetBrains Mono Bundled"')
                """)!;
            Check(matches == "true", "The app selected the bundled SSH font at size 14");
        }
        await InvokeAsync(host, "CloseTabAsync", tab);
    }
}

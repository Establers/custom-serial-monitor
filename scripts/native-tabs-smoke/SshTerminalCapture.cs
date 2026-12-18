using System.Text;
using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    // Same local xterm page, settings bridge and bytes for both builds. No socket.
    private static async Task CaptureSshTerminalAsync(object host, object serial, bool current)
    {
        var model = Field(serial, "_viewModel");
        if (current) await Until(() => (bool)Get(model, "TabReady"), "Shared terminal settings loaded");
        var type = Field(host, "_sshProfiles").GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!;
        var profile = Activator.CreateInstance(type, "Board", "board.invalid", 22, "test", null)!;
        Call(host, "OpenSsh", profile, null);
        var tab = Field(host, "_active");
        var terminal = Field(tab, "_terminal");
        var view = Get(terminal, "View");
        Set(view, "RequestedTheme", Enum.Parse(Xaml("ElementTheme"), "Dark"));
        Set(view, "Width", 740d);
        Set(view, "Height", 204d);
        await Until(() => (bool)Get(tab, "IsLoaded") && (double)Get(tab, "ActualWidth") > 0,
            "SSH tab arranged before capture");
        await InvokeAsync(tab, "InitializeTerminalAsync");
        var web = Get(view, "CoreWebView2");
        var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
        var format = Enum.Parse(capture.GetParameters()[0].ParameterType, "Png");

        async Task CheckFontAsync(string reason)
        {
            var family = JsonSerializer.Serialize("Consolas, \"Cascadia Mono\", monospace");
            const int size = 13;
            var script = $"terminal.options.fontFamily === {family} && terminal.options.fontSize === {size}";
            for (var i = 0; i < 50; i++)
            {
                if (await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", script)! == "true")
                {
                    Checks.Add(reason);
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException($"{reason} (expected {family} at {size}px)");
        }

        if (current) await CheckFontAsync("SSH measures the first grid using the independent SSH font");
        Call(tab, "ApplyAppearance");

        async Task CaptureAsync(string name)
        {
            using var stream = new InMemoryRandomAccessStream();
            await (IAsyncAction)capture.Invoke(web, [format, stream])!;
            Check(stream.Size > 0, name + " WebView captured");
            await WritePngAsync(stream, name);
        }

        async Task SampleAsync(int session, string name, string output)
        {
            Call(terminal, "Post", new { type = "start", session });
            Call(terminal, "Post", new { type = "output", session, sequence = 1,
                bytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(output)) });
            await Task.Delay(400);
            var sample = await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                "terminal.buffer.active.getLine(0).translateToString(true)")!;
            Check(sample.Contains(output.Split('\r')[0]), name + " first row rendered");
            await CaptureAsync(name);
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
            await CheckFontAsync("SSH session uses the independent SSH font");
            Call(host, "Select", serial);
            Set(model, "XtermFontSize", 15);
            Call(host, "Select", tab);
            await CheckFontAsync("Changing the serial font does not affect SSH");
            await Task.Delay(350);
            await CaptureAsync("ssh-custom.png");
            Set(model, "XtermFontSize", 13);
            var preserved = await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                "session === 2 && terminal.buffer.active.getLine(0).translateToString(true).includes('systemctl')")!;
            Check(preserved == "true", "Font changes preserve SSH output and session");
        }
        await InvokeAsync(host, "CloseTabAsync", tab);
    }
}

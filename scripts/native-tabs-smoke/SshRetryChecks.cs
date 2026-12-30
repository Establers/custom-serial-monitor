using System.Net;
using System.Net.Sockets;
using Windows.Foundation;

public static partial class StartupHook
{
    // Leave the last completed step on disk even if the UI queue stops and
    // Finish() never gets a chance to run. No addresses, credentials or PTY data.
    private static Task RetryStepAsync(string step) => File.AppendAllTextAsync(
        Path.Combine(Path.GetDirectoryName(Output)!, "ssh-retry.txt"), $"{DateTimeOffset.UtcNow:O} {step}\n");

    private static async Task CheckSshRetriesAsync(object host, object first, object model)
    {
        static string Setting(string name) => Environment.GetEnvironmentVariable("SM_TEST_SSH_" + name)!;
        await ConnectMock(model);
        await SetUpTab(host, first, duplicate: true, connect: false);
        var second = Field(host, "_active");
        await Until(() => (bool)Field(second, "_isXtermReady"), "Second serial tab ready");
        Call(host, "SelectFromHeader", first);

        // A saved login for the corrected address must not override explicit input.
        var port = int.Parse(Setting("PORT"));
        var store = Field(host, "_sshProfiles");
        var profile = Activator.CreateInstance(store.GetType().Assembly.GetType("SerialMonitor.Ssh.SshProfile")!,
            "", "127.0.0.1", port, "test", null)!;
        var pin = (string)Call(store, "PinPath", profile)!;
        var fingerprint = "ssh-ed25519 " + Setting("PIN");
        Check(Path.GetFullPath(pin).StartsWith(Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests") +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Only seed a disposable profile");
        Directory.CreateDirectory(Path.GetDirectoryName(pin)!);
        await File.WriteAllTextAsync(pin, fingerprint);
        await InvokeAsync(store, "RememberConnectionAsync", profile, CancellationToken.None);
        await InvokeAsync(store, "SavePasswordAsync", profile, "stale-test-password", fingerprint, CancellationToken.None);

        // Accept each TCP connection but send no SSH banner. Use the real timeout,
        // one port and the actual new-tab / reconnect dialogs throughout.
        const string silentHost = "127.0.0.2";
        using var silent = new TcpListener(IPAddress.Parse(silentHost), port);
        silent.Start();
        const int failures = 5;
        object? tab = null;
        for (var attempt = 1; attempt <= failures + 1; attempt++)
        {
            var corrected = attempt > failures;
            await RetryStepAsync($"Opening setup {attempt}");
            if (tab is null) Call(host, "AddNew");
            else Press(Field(tab, "_connect"));
            await Task.Delay(450);
            var dialog = Dialog(first);
            if (tab is null)
            {
                Set(Named(dialog, "NewSshTab"), "IsChecked", true);
                await Task.Delay(200);
                Set(Named(dialog, "SshHost"), "Text", silentHost);
                Set(Named(dialog, "SshPort"), "Text", port.ToString());
                Set(Named(dialog, "SshUser"), "Text", "test");
            }
            var address = Named(dialog, "SshHost");
            var password = Named(dialog, "SshSecret");
            Check((string)Get(address, "Text") == silentHost && (string)Get(password, "Password") == "",
                $"Attempt {attempt} retains the failed host without a password");
            if (corrected)
            {
                FocusGroupControl(address);
                Set(address, "Text", "127.0.0.1");
                await Until(() => (string)Get(password, "PlaceholderText") != "", "Saved login offered after correcting the host");
            }
            FocusGroupControl(password);
            Set(password, "Password", Setting("PASSWORD"));
            await Until(() => (bool)Get(dialog, "IsPrimaryButtonEnabled"), "Manual login ready");
            await RetryStepAsync($"Submitting {attempt}");
            Confirm(dialog);
            if (tab is null)
            {
                await Until(() => Field(host, "_active").GetType().Name == "SshTab", "New SSH tab opened");
                tab = Field(host, "_active");
            }
            await Until(() => !(bool)Get(tab, "HasDialog") && Field(tab, "_connection") is not null,
                $"Attempt {attempt} started");
            Check(Field(host, "_active") == tab, "Reused the same SSH tab");
            if (corrected) break;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var client = await silent.AcceptTcpClientAsync(timeout.Token);
            await RetryStepAsync($"Waiting for banner timeout {attempt}");
            var running = (Task)Field(tab, "_running");
            await Task.Delay(500);
            Check(!running.IsCompleted, "UI dispatched during the SSH wait");
            await running.WaitAsync(timeout.Token);
            Check(Field(tab, "_failure") is not null && Field(tab, "_connection") is null &&
                Field(tab, "_session") is null && (bool)Get(tab, "CanConfigure") &&
                !(bool)Get(host, "Blocked") && FindOpenDialog(first) is null, $"Failure {attempt} released the UI and session");
            await RetryStepAsync($"Failure {attempt} completed");
        }

        await Until(() => (bool)Get(tab!, "CanBrowseFiles"), "Authenticated using the manually supplied password");
        await RetryStepAsync("Shell connected");
        await CheckRetryWindowAsync(host, first, tab!, Path.Combine(Setting("ROOT"), "received.bin"));
        Press(Field(tab!, "_disconnect"));
        await Until(() => Field(tab!, "_connection") is null, "Disconnected after retry");
        await InvokeAsync(model, "DisconnectAsync", CancellationToken.None);
        await RetryStepAsync("Finished");
    }

    private static async Task CheckRetryWindowAsync(object host, object first, object tab, string received)
    {
        var view = Get(Field(tab, "_terminal"), "View");
        var web = Get(view, "CoreWebView2");
        async Task<string> Script(string code) => await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", code)!;
        await Task.Delay(4500);
        Check(!(bool)Get(host, "Blocked") && FindOpenDialog(first) is null, "No modal dialog after authentication");
        Check(await Script("document.hasFocus() && document.activeElement === terminal.textarea && !terminal.options.disableStdin") == "true",
            "Terminal accepts keyboard input without a focus repair");
        await RetryStepAsync("Testing terminal keyboard input");
        var hwnd = GetFocus();
        GetWindowThreadProcessId(hwnd, out var pid);
        Check(hwnd != 0 && pid == Environment.ProcessId, "Only type into the test window");
        // Allow WM_CHAR to run before key-up; queuing both together can double a character in WebView2.
        foreach (var (key, scan) in new[] { (0x44, 0x20), (0x45, 0x12), (0x4D, 0x32), (0x4F, 0x18) })
        {
            var flags = 1 | (scan << 16);
            Check(PostMessage(hwnd, 0x100, (nuint)key, flags), "Queued terminal key down");
            await Task.Delay(60);
            Check(PostMessage(hwnd, 0x101, (nuint)key, flags | unchecked((int)0xc0000000)), "Queued terminal key up");
        }
        await Until(() => File.Exists(received) && ReadActiveLog(received) == "demo", "Server received the exact keystrokes");
        await UntilEchoAsync();
        await RetryStepAsync("Echo displayed, testing Ctrl+Tab");
        PressSearchChord(0x09, 0x0f, shift: false);
        await Until(() => Field(host, "_active") == first && !ShownInRow(tab), "Ctrl+Tab switched away from SSH");
        Call(host, "SelectFromHeader", tab);
        await Until(() => Field(host, "_active") == tab && ShownInRow(tab), "Tab header restored SSH");
        Check(ReadActiveLog(received) == "demo", "Tab switch did not send input to the server");

        await RetryStepAsync("Testing window layout and close");
        var window = Get(host, "AppWindow");
        var size = (Windows.Graphics.SizeInt32)Get(window, "Size");
        var width = (double)Get(view, "ActualWidth");
        Call(window, "Resize", new Windows.Graphics.SizeInt32(size.Width + 64, size.Height + 64));
        await Until(() => (double)Get(view, "ActualWidth") > width, "XAML grew with the native window");
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var main = process.MainWindowHandle;
        Check(main != 0 && PostMessage(main, 0x0010, 0, 0), "Posted WM_CLOSE to the test window");
        await Until(() => FindOpenDialog(first) is { } prompt && (double)Get(prompt, "ActualWidth") > 0,
            "Window close reached the confirmation dialog");
        Call(Dialog(first), "Hide");
        await Until(() => !(bool)Get(host, "Blocked") && (bool)Get(tab, "CanBrowseFiles"), "Cancelled close with an active SSH session");

        async Task UntilEchoAsync()
        {
            for (var i = 0; i < 50; i++)
            {
                if (await Script("terminal.buffer.active.getLine(terminal.buffer.active.cursorY).translateToString(true).endsWith('demo')") == "true")
                    return;
                await Task.Delay(50);
            }
            throw new TimeoutException("The server received input but the echo was not displayed");
        }
    }
}

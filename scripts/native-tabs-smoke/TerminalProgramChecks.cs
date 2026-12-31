using System.Diagnostics;
using System.Text.Json;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    private static async Task CaptureTerminalWindowAsync(string file)
    {
        using var process = Process.GetCurrentProcess();
        var handle = process.MainWindowHandle;
        GetWindowThreadProcessId(handle, out var pid);
        if (handle == 0 || pid != Environment.ProcessId || !GetClientRect(handle, out var client))
            throw new InvalidOperationException("Cannot capture the disposable terminal window.");
        var pixels = await Task.Run(() => CaptureTerminalPixels(handle, client));
        await WritePixelsAsync(file, pixels, client.Width, client.Height, BitmapAlphaMode.Ignore);
    }

    private static async Task CheckTerminalProgramsAsync(object host, object serial, object tab, object view, object web)
    {
        // Drive the real xterm onData path inside the disposable app. Never send desktop keystrokes.
        async Task<string> Js(string script) =>
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", script)!;
        Task Input(string text) => Js($"terminal.input({JsonSerializer.Serialize(text)},true)");
        async Task CaptureProgram(string file)
        {
            await Task.Delay(240);
            var method = web.GetType().GetMethod("CapturePreviewAsync")!;
            using var stream = new InMemoryRandomAccessStream();
            await (IAsyncAction)method.Invoke(web, [Enum.Parse(method.GetParameters()[0].ParameterType, "Png"), stream])!;
            await WritePngAsync(stream, file + ".png");
        }
        async Task Expect(string condition, string reason)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(18))
            {
                if (await Js($"(() => {{const s=terminalScreen(session); if(!s) return false; const lines=s.lines.join('\\n'); return {condition};}})()") == "true")
                {
                    Checks.Add(reason);
                    return;
                }
                await Task.Delay(100);
            }
            await CaptureProgram("program-failure");
            throw new TimeoutException(reason + " / " + Get(tab, "Status"));
        }
        async Task Prompt()
        {
            await Expect("!s.alternate && /^[a-z]:.*Firmware>$/i.test(s.lines[s.cursor.y])", "Child exited to the original CMD prompt");
        }

        var app = Get(host, "AppWindow");
        var originalSize = (Windows.Graphics.SizeInt32)Get(app, "Size");
        await Input("cls\r\"%SM_CODEX%\" --no-daemon\r");
        await Expect("lines.includes('OpenAI Codex') && lines.includes('shortcuts')", "Real Codex CLI reached interactive input");
        await CaptureProgram("codex-start");
        await Input("SM-CHECK 한글 터미널");
        await Expect("lines.includes('SM-CHECK') && lines.includes('한글')", "Codex composer displays mixed Korean and English");
        await Task.Delay(450);
        await Input("\r");
        await Expect("lines.includes('LOCAL-RESPONSE') && lines.includes('한글 확인')", "Codex rendered the local fixture response");
        await Task.Delay(500);
        CheckTerminalFit(tab, view);
        await CaptureProgram("codex-response");
        await CaptureTerminalWindowAsync("codex-window.png");
        var originalColumns = int.Parse(await Js("terminal.cols"));
        Call(host, "Select", serial);
        await Task.Delay(500);
        Call(host, "Select", tab);
        ResizeTerminalWindow(host, 820, 560);
        await Expect($"s.cols !== {originalColumns} && lines.includes('LOCAL-RESPONSE')", "Codex repainted after tab switch and resize");
        CheckTerminalFit(tab, view);
        Call(app, "Resize", originalSize);
        await Expect($"s.cols === {originalColumns} && lines.includes('LOCAL-RESPONSE')", "Codex refitted the restored window");
        CheckTerminalFit(tab, view);
        await Input("/status");
        await Expect("lines.includes('/status')", "Codex command palette remains interactive");
        await Task.Delay(300);
        await Input("\x1b");
        await Task.Delay(200);
        await Input("\x03");
        await Expect("!lines.includes('/status') && lines.includes('OpenAI Codex')", "Ctrl+C cleared the draft");
        await Input("/quit");
        await Expect("lines.includes('/quit')", "Codex received its quit command");
        await Task.Delay(300);
        await Input("\r");
        await Prompt();

        await Input("\"%SM_GIT%\" --version\r");
        await Expect("lines.includes('git version')", "Git CLI completed");
        await Input("\"%SM_PYTHON%\" -I -S -q\r");
        await Expect("lines.includes('>>>')", "Python REPL prompt");
        await Input("print('python-한글', 6*7)\r");
        await Expect("lines.includes('python-한글 42')", "Python interactive result");
        await Input("raise SystemExit\r"); // -S omits the site module's exit() helper.
        await Prompt();

        // Exercise the native dispatcher while the child fills multiple output buffers.
        await Input("\"%SM_PYTHON%\" -I -S -c \"import sys;print('STREAM-'+'BEGIN',flush=True);sys.stdout.write(('x'*72+'\\n')*24000);print('STREAM-'+'END')\"\r");
        await Expect("lines.includes('STREAM-BEGIN') || lines.includes('x'.repeat(48)) || lines.includes('STREAM-END')",
            "Background output started");
        var pulse = Stopwatch.StartNew();
        long longest = 0;
        for (var i = 0; i < 12; i++)
        {
            ResizeTerminalWindow(host, i % 2 == 0 ? 840 : 980, 620);
            if (i == 2) Call(host, "Select", serial);
            if (i == 7) Call(host, "Select", tab);
            await Task.Delay(50);
            longest = Math.Max(longest, pulse.ElapsedMilliseconds);
            pulse.Restart();
        }
        Check(longest < 2000 && Field(host, "_active") == tab && !(bool)Get(Get(host, "Responsiveness"), "DispatchStalled"),
            $"24,000 output lines with tab switches and resizes, longest 50 ms UI probe {longest} ms");
        await Expect("lines.includes('STREAM-END')", "Final line survived the output burst");
        CheckTerminalFit(tab, view);
        await Prompt();

        await Input("\"%SM_NODE%\" -i\r");
        await Expect("lines.includes('Welcome to Node')", "Node REPL prompt");
        await Input("'node-' + (21*2)\r");
        await Expect("lines.includes('node-42')", "Node interactive result");
        await Input(".exit\r");
        await Prompt();

        await Input("\"%SM_PWSH%\" -NoProfile -NoLogo -NoExit -Command \"Set-PSReadLineOption -HistorySaveStyle SaveNothing; Write-Output (3*7)\"\r");
        await Expect("lines.includes('PS ') && lines.includes('Firmware>')", "PowerShell 7 interactive prompt");
        await Input("Write-Output ('ps-' + (6*7))\r");
        await Expect("lines.includes('ps-42')", "PowerShell interactive result");
        await Input("exit\r");
        await Prompt();

        await Input("\"%SM_BASH%\" --noprofile --norc -i\r");
        await Expect("lines.includes('bash-')", "Git Bash interactive prompt");
        await Input("echo bash-$((6*7))\r");
        await Expect("lines.includes('bash-42')", "Git Bash interactive result");
        await Input("exit\r");
        await Prompt();

        // Repeating a test in the same build workspace must never edit a previous file.
        var filename = $"sample-{Guid.NewGuid():N}.txt";
        await Input($"\"%SM_VIM%\" -Nu NONE -i NONE -n {filename}\r");
        await Expect($"lines.includes('{filename}') && lines.includes('~')", "Vim startup");
        await Input("iVIM-TEST");
        await Expect("lines.includes('VIM-TEST')", "Vim insert mode");
        await Input("\x1b");
        await Task.Delay(320);
        await Input(":wq\r");
        await Prompt();
        var sample = Path.Combine(Path.GetTempPath(), "Firmware", filename);
        Check(File.ReadAllText(sample).Trim() == "VIM-TEST", "Vim saved the exact input in its test folder");
        await Input("exit 0\r");
        await Until(() => Field(tab, "_lifetime") is null, "Shell exited after running all programs");
        await InvokeAsync(host, "CloseTabAsync", tab);
        Check(Field(host, "_active") == serial, "Original serial tab still responsive");
    }
}

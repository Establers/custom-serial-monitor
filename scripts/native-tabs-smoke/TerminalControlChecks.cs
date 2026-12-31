using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Windows.Foundation;
using Windows.Storage.Streams;

public static partial class StartupHook
{
    // Both the GUI and this copy of serialctl are isolated under the build's TEMP.
    private static async Task CheckTerminalControlAsync(object host, object serial, object tab, object toolbar, object web, string cli)
    {
        var button = Named(toolbar, "TerminalAccess");
        var policy = Get(host, "TerminalPolicy");
        await Until(() => (bool)Get(policy, "Ready"), "Window policy loaded");
        Check((int)Get(policy, "ScopeIndex") == 3, "Disposable profile can explicitly grant input");
        async Task SelectAsync(string action)
        {
            Press(button);
            var menu = await WaitForMenuAsync(button, "Terminal permissions menu");
            Call(Activator.CreateInstance(Xaml("Automation.Peers.MenuFlyoutItemAutomationPeer"), Named(menu, action))!, "Invoke");
        }
        async Task GrantAsync(bool input, bool cancel = false)
        {
            await SelectAsync(input ? "TerminalAllowInput" : "TerminalAllowRead");
            await Until(() => FindOpenDialog(serial) is not null, "Terminal permission requires confirmation");
            await Task.Delay(400);
            var dialog = Dialog(serial);
            Check(Get(dialog, "DefaultButton").ToString() == "Close", "Permission defaults to cancel");
            if (input) await CaptureElementAsync(Named(dialog, "BackgroundElement"), "terminal-consent.png");
            if (cancel) Call(dialog, "Hide");
            else Confirm(dialog);
            await Until(() => !(bool)Field(tab, "_granting") && !(bool)Get(tab, "HasDialog"), "Permission dialog closed");
            if (!cancel)
                await Until(() => Field(tab, "_pipe") is { } pipe && (bool)Get(pipe, "IsListening"), "Grant registered");
        }
        static Process Start(string exe, params string[] args)
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return Process.Start(start)!;
        }
        async Task<JsonElement> Cli(params string[] args)
        {
            using var proc = Start(cli, args);
            var raw = await proc.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(8));
            return JsonSerializer.Deserialize<JsonElement>(raw);
        }
        static JsonElement Data(JsonElement response)
        {
            if (!response.GetProperty("success").GetBoolean()) throw new InvalidOperationException(response.GetRawText());
            return response.GetProperty("data");
        }
        static string Revision(JsonElement data) => data.GetProperty("revision").GetString()!;
        static bool Contains(JsonElement data, string text) =>
            data.GetProperty("screen").GetProperty("lines").EnumerateArray().Any(line => line.GetString()!.Contains(text));

        using var mcp = Start(cli, "mcp");
        var id = 0;
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            await mcp.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters }));
            var line = await mcp.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
            return JsonSerializer.Deserialize<JsonElement>(line!).GetProperty("result");
        }
        async Task<JsonElement> Tool(string op, object args) =>
            (await Rpc("tools/call", new { name = "serial_terminal_" + op, arguments = args })).GetProperty("structuredContent");
        try
        {
            await Rpc("initialize", new { protocolVersion = "2025-06-18" });
            await mcp.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var before = Data(await Tool("list", new { }));
            Check(before.GetProperty("terminals").GetArrayLength() == 0, "Unshared terminals are invisible");
            await GrantAsync(false, cancel: true);
            Check(Field(tab, "_grant") is null, "Dismissing consent never publishes the terminal");
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                """terminal.input('"%SERIAL_TABS_CONTROL_PROBE%" terminal-demo\r',true)""")!;
            await GrantAsync(false);
            var row = Data(await Cli("terminal", "list")).GetProperty("terminals").EnumerateArray().Single();
            var terminalId = row.GetProperty("terminalId").GetString()!;
            Check(!row.GetProperty("allowInput").GetBoolean(), "CLI sees read-only access");
            var first = Data(await Tool("read", new { terminalId }));
            Check(Contains(first, "Type ? for help"), "Agent can discover help in the running program");
            var denied = await Tool("input", new { terminalId, revision = Revision(first), requestId = "blocked", text = "?", enter = true });
            Check(denied.GetProperty("error").GetProperty("code").GetString() == "permission_denied", "Reading alone cannot type");
            await GrantAsync(true);
            await CaptureElementAsync(toolbar, "terminal-control.png");
            var old = terminalId;
            terminalId = Data(await Tool("list", new { })).GetProperty("terminals").EnumerateArray().Single().GetProperty("terminalId").GetString()!;
            Check(old != terminalId && !(await Tool("read", new { terminalId = old })).GetProperty("success").GetBoolean(),
                "Changing grant invalidates the old target");

            async Task<JsonElement> ReadUntilAsync(Func<JsonElement, bool> ready)
            {
                for (var i = 0; i < 30; i++)
                {
                    var read = Data(await Tool("read", new { terminalId }));
                    if (read.GetProperty("canInput").GetBoolean() && ready(read)) return read;
                    await Task.Delay(80);
                }
                throw new TimeoutException("Waiting for terminal screen");
            }
            var prompt = await ReadUntilAsync(d => Contains(d, "Type ? for help"));
            Call(tab, "Rename", "Bench A");
            var renamed = Data(await Tool("list", new { })).GetProperty("terminals").EnumerateArray().Single();
            var nameOk = renamed.GetProperty("tabName").GetString() == "Bench A";
            Call(tab, "Rename", "");
            prompt = await ReadUntilAsync(d => Contains(d, "Type ? for help"));
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", """
                for (const type of ['compositionstart','compositionupdate'])
                  terminal.textarea.dispatchEvent(new CompositionEvent(type,{bubbles:true,data:'초안'}));
                """)!;
            var composing = Data(await Tool("read", new { terminalId }));
            var imeOk = !composing.GetProperty("canInput").GetBoolean() && !Contains(composing, "초안");
            var refused = await Tool("input", new { terminalId, revision = Revision(prompt), requestId = "ime", key = "Enter" });
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                """terminal.textarea.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true,data:''}))""")!;
            Check(nameOk && imeOk && !refused.GetProperty("success").GetBoolean(),
                $"Discovery reflects rename ({nameOk}), IME pre-edit is private and non-editable ({imeOk}), stale Enter rejected ({!refused.GetProperty("success").GetBoolean()})");
            prompt = await ReadUntilAsync(d => Contains(d, "Type ? for help"));
            var help = new { terminalId, revision = Revision(prompt), requestId = "help-1", text = "?", enter = true };
            Check(Data(await Tool("input", help)).GetProperty("written").GetBoolean(), "MCP delivers one line");
            Check((await Tool("input", help)).GetProperty("error").GetProperty("code").GetString() == "duplicate_request",
                "Duplicate request rejected");
            var options = await ReadUntilAsync(d => Contains(d, "Version"));
            Check(!(await Tool("input", new { terminalId, revision = Revision(prompt), requestId = "old", key = "Enter" }))
                .GetProperty("success").GetBoolean(), "Stale revision rejected");
            Data(await Cli("terminal", "input", "--terminal", terminalId, "--revision", Revision(options),
                "--request-id", "down-1", "--key", "Down"));
            var chosen = Data(await Tool("read", new { terminalId, after = Revision(options), waitMs = 3000 }));
            var oldScreen = options.GetProperty("screen");
            var newScreen = chosen.GetProperty("screen");
            Check(chosen.GetProperty("changed").GetBoolean() &&
                oldScreen.GetProperty("lines").GetRawText() == newScreen.GetProperty("lines").GetRawText() &&
                oldScreen.GetProperty("styles").GetRawText() != newScreen.GetProperty("styles").GetRawText(),
                "Selection changed using color alone");
            var capture = web.GetType().GetMethod("CapturePreviewAsync")!;
            using var stream = new InMemoryRandomAccessStream();
            await (IAsyncAction)capture.Invoke(web, [Enum.Parse(capture.GetParameters()[0].ParameterType, "Png"), stream])!;
            await WritePngAsync(stream, "terminal-menu-demo.png");
            Data(await Tool("input", new { terminalId, revision = Revision(chosen), requestId = "choose-1", key = "Enter" }));
            var version = await ReadUntilAsync(d => Contains(d, "Firmware v7.42") && Contains(d, "Label>"));
            Data(await Tool("input", new { terminalId, revision = Revision(version), requestId = "label-1", text = "실험실", enter = true }));
            var label = await ReadUntilAsync(d => Contains(d, "Saved label = 실험실"));
            Check(Contains(label, "Firmware v7.42"), "Verified custom CLI result and Korean input");
            Data(await Tool("input", new { terminalId, revision = Revision(label), requestId = "done-1", key = "Escape" }));
            await ReadUntilAsync(d => Contains(d, "FieldBench finished"));
            await SelectAsync("TerminalRevoke");
            await Until(() => Field(tab, "_grant") is null, "Revoked access in toolbar");
            Check(!(await Tool("read", new { terminalId })).GetProperty("success").GetBoolean(), "Revoked access cannot read");
            await Until(() => OpenMenu(button) is null && (bool)Get(button, "IsEnabled"), "Permissions menu dismissed");
            await Task.Delay(300);
            await GrantAsync(true);
            Set(policy, "ScopeIndex", 1);
            Check(Field(tab, "_grant") is null, "Window permission reduction revoked access immediately");
            await Until(() => (bool)Get(policy, "Ready"), "Test policy saved");
            Set(policy, "ScopeIndex", 3);
            await Until(() => (bool)Get(policy, "Ready"), "Test policy restored");
            Check(Field(tab, "_grant") is null, "Increasing window permission does not restore the grant");
            Press(Named(toolbar, "TerminalNew"));
            await Until(() => Field(host, "_active") != tab, "Distinct terminal for restart test");
            var second = Field(host, "_active");
            await Until(() => (bool)Field(second, "_hasOutput"), "Second command prompt started");
            var allow = InvokeAsync(second, "AllowAsync", false);
            await Until(() => FindOpenDialog(serial) != null, "Second tab requires its own consent");
            await Task.Delay(400);
            Confirm(Dialog(serial));
            await allow;
            await Until(() => Field(second, "_pipe") is { } p && (bool)Get(p, "IsListening"), "Second grant ready");
            var previousId = Data(await Tool("list", new { })).GetProperty("terminals").EnumerateArray().Single()
                .GetProperty("terminalId").GetString();
            Press(Field(second, "_action"));
            await Task.Delay(450);
            Confirm(Dialog(serial));
            await Until(() => Field(second, "_lifetime") is null, "Stopped a shared terminal");
            Press(Field(second, "_action"));
            await Until(() => Field(second, "_lifetime") is not null && (bool)Field(second, "_hasOutput"),
                "Restarted terminal with a new process");
            Check(!(await Tool("read", new { terminalId = previousId })).GetProperty("success").GetBoolean() &&
                Data(await Tool("list", new { })).GetProperty("terminals").GetArrayLength() == 0,
                "Restart never restores the old grant");
            var close = InvokeAsync(host, "CloseTabAsync", second);
            await Task.Delay(450);
            Confirm(Dialog(serial));
            await close;
            Check(Field(host, "_active") == tab, "Original session kept after restart test");
        }
        finally
        {
            mcp.StandardInput.Close();
            if (!mcp.HasExited) await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

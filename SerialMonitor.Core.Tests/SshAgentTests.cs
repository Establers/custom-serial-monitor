using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    public static bool HasLinuxPeer => Environment.GetEnvironmentVariable("SM_TEST_LIBRARY_PORT") is not null;

    [Fact(Skip = "Run scripts/test_ssh_shared_library.py with WSL.", SkipUnless = nameof(HasLinuxPeer))]
    public async Task SshSharedLibraryLinuxClientThroughRealWorker()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(80));
        var token = deadline.Token;
        await using var gui = await SimulatedGui.StartAsync(reservations: true);
        gui.Device.SharedInstanceId = gui.InstanceId;
        string Setting(string key) => Environment.GetEnvironmentVariable("SM_TEST_LIBRARY_" + key)!;
        using var connection = await SerialAgentConnection.ConnectAsync(
            new("loopback", "127.0.0.1", int.Parse(Setting("PORT")), "test", null), Setting("PASSWORD"), new(Setting("ROOT")),
            (prompt, _) => Task.FromResult(prompt.Fingerprint == "ssh-ed25519 " + Setting("PIN")), token);
        var active = connection.RunAsync(Path.Combine(AppContext.BaseDirectory, "serialctl.exe"),
            new(gui.InstanceId, "COM7", 1, false, true, true), _ => { }, token);
        try
        {
            while (!File.Exists(Path.Combine(Setting("ROOT"), "complete")))
            {
                if (active.IsCompleted) await active;
                await Task.Delay(20, token);
            }
            Assert.Equal(7, gui.Device.SendCount);
            Assert.Equal(new byte[] { 0, 170, 255 }, gui.Device.LastTx);
            Assert.Equal(1, gui.Device.DisconnectCount);
            Assert.Equal(2, gui.Device.Generation);
            Assert.Equal(57600, gui.Device.SharedBaudRate);
            Assert.False(gui.Device.Reserved);
        }
        finally
        {
            await deadline.CancelAsync();
            try { await active.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    [Fact]
    public async Task SshFramesRoundTripBinaryAndSeparateClients()
    {
        var token = TestContext.Current.CancellationToken;
        var input = new byte[98313];
        new Random(77).NextBytes(input);
        using var data = new MemoryStream(input);
        using var frames = new MemoryStream();
        await SerialAgent.WriteFramesAsync(data, frames, token);
        frames.Write(new byte[4]);
        frames.WriteByte((byte)'C');
        frames.Position = 0;
        using var output = new MemoryStream();
        await SerialAgent.ReadFramesAsync(frames, output, token);
        Assert.Equal(input, output.ToArray());
        Assert.Equal((int)'C', frames.ReadByte());
    }

    [Fact]
    public async Task SshFramingStopsOnInvalidOrTruncatedPackets()
    {
        var token = TestContext.Current.CancellationToken;
        using var oversized = new MemoryStream([0, 0, 128, 1]);
        using var truncated = new MemoryStream([0, 0, 0, 2, 1]);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => SerialAgent.ReadFramesAsync(oversized, output, token));
        await Assert.ThrowsAsync<EndOfStreamException>(() => SerialAgent.ReadFramesAsync(truncated, output, token));
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SshShareLimitsDiscoveryAndDispatchToTheSharedTab(bool readOnly)
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var other = await SimulatedGui.StartAsync();
        gui.Device.LastError = @"C:\private-directory\some-log.txt";
        var share = new SharedSerialSession(gui.InstanceId, "COM7", 1);
        await using var mcp = await McpSession.StartAsync(gui.InstanceId, readOnly: readOnly, share: share);

        async Task<JsonElement> Call(string operation, object args) =>
            (await mcp.CallAsync("serial_" + operation, args)).GetProperty("structuredContent");
        var caps = (await Call("get_capabilities", new { summary = true })).GetProperty("data");
        var names = caps.GetProperty("toolNames").EnumerateArray().Select(t => t.GetString()).ToArray();
        Assert.DoesNotContain("serial_connect", names);
        Assert.DoesNotContain("serial_sequence_start", names);
        Assert.Equal(!readOnly, names.Contains("serial_send_and_capture"));
        var list = (await Call("list_instances", new { })).GetProperty("data").GetProperty("instances");
        var tab = Assert.Single(list.EnumerateArray());
        Assert.Equal(gui.InstanceId, tab.String("instanceId"));
        foreach (var key in new[] { "processId", "pipeName", "controlPipeName" })
            Assert.False(tab.TryGetProperty(key, out _));
        var doctor = (await Call("doctor", new { })).GetProperty("data");
        Assert.False(doctor.TryGetProperty("cliPath", out _));
        Assert.DoesNotContain("private-directory", doctor.GetRawText());
        var statusReply = await mcp.CallAsync("serial_get_status", new { });
        Assert.DoesNotContain("private-directory", statusReply.GetRawText());
        var missing = await mcp.CallAsync("serial_read_capture", new { captureId = Guid.NewGuid().ToString("N") });
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("SerialMonitorCliMcpTests", missing.GetRawText());
        Assert.Equal(1, doctor.GetProperty("instanceCount").GetInt32());
        Assert.Equal(names.Length, doctor.GetProperty("toolCount").GetInt32());

        foreach (var (op, args) in new (string, object)[]
        {
            ("get_status", new { instanceId = other.InstanceId }),
            ("doctor", new { instanceId = other.InstanceId }),
            ("disconnect", new { }),
            ("send", new { command = "status" }),
            ("send_and_capture", new { command = "status", requestId = "other", instanceId = other.InstanceId }),
            ("send_and_capture", new { command = "status", requestId = "other", port = "COM9" }),
            ("send_and_capture", new { command = "status", requestId = "other", sessionGeneration = 2 }),
            ("send_and_capture", new { command = "status" })
        })
            Assert.False((await Call(op, args)).GetProperty("success").GetBoolean());
        Assert.Equal(0, gui.Device.SendCount);
        Assert.Equal(0, other.Device.SendCount);
        Assert.Equal(0, gui.Device.DisconnectCount);
        var allowed = await Call("send_and_capture", new { command = "status", requestId = "one", durationMs = 0,
            instanceId = gui.InstanceId, sessionGeneration = 1 });
        Assert.Equal(!readOnly, allowed.GetProperty("success").GetBoolean());
        if (!readOnly)
        {
            var capture = allowed.GetProperty("data").GetProperty("capture");
            Assert.NotNull(capture.String("captureId"));
            Assert.False(capture.TryGetProperty("rawFile", out _));
            Assert.False(capture.TryGetProperty("textFile", out _));
        }
        Assert.Equal(readOnly ? 0 : 1, gui.Device.SendCount);
    }

    [Fact]
    public async Task SshShareNeverFollowsAReconnectedPort()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var share = new SharedSerialSession(gui.InstanceId, "COM7", 2);
        await using var mcp = await McpSession.StartAsync(gui.InstanceId, share: share);
        var result = await mcp.CallAsync("serial_send_and_capture", new { command = "status", requestId = "old",
            instanceId = gui.InstanceId, sessionGeneration = 2 });
        Assert.Equal("session_mismatch", result.GetProperty("structuredContent").GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);
    }

    [Fact]
    public async Task SshShareRequiresAnExplicitTargetWhenDispatchingToANewWorker()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var share = new SharedSerialSession(gui.InstanceId, "COM7", 1);
        await using var mcp = await McpSession.StartAsync(gui.InstanceId, share: share);
        foreach (var args in new object[]
        {
            new { command = "status", requestId = "old-client", durationMs = 0 },
            new { command = "status", requestId = "old-tab", durationMs = 0, instanceId = "other", sessionGeneration = 1 },
            new { command = "status", requestId = "old-session", durationMs = 0, instanceId = gui.InstanceId, sessionGeneration = 3 }
        })
            Assert.True((await mcp.CallAsync("serial_send_and_capture", args)).GetProperty("isError").GetBoolean());
        Assert.Equal(0, gui.Device.SendCount);
    }

    [Fact]
    public async Task SshShareNeverLeaksOtherConnectionsOrTheirCaptures()
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var local = await McpSession.StartAsync(gui.InstanceId);
        async Task<string> Capture(string label)
        {
            var result = await local.CallAsync("serial_capture_rx", new { durationMs = 0, requestId = label });
            return result.GetProperty("structuredContent").GetProperty("data").GetProperty("capture").String("captureId")!;
        }
        var previous = await Capture("old-board");
        gui.Device.Generation = 2;
        var current = await Capture("current-board");
        await using var remote = await McpSession.StartAsync(gui.InstanceId, readOnly: true,
            share: new(gui.InstanceId, "COM7", 2));
        var captures = (await remote.CallAsync("serial_list_captures", new { limit = 1 }))
            .GetProperty("structuredContent").GetProperty("data");
        Assert.Equal(1, captures.Integer("totalCount", -1));
        Assert.False(captures.GetProperty("hasMore").GetBoolean());
        Assert.Equal(current, Assert.Single(captures.GetProperty("captures").EnumerateArray()).String("captureId"));
        Assert.True((await remote.CallAsync("serial_read_capture", new { captureId = previous })).GetProperty("isError").GetBoolean());
        Assert.False((await local.CallAsync("serial_read_capture", new { captureId = previous })).GetProperty("isError").GetBoolean());
        Assert.False((await remote.CallAsync("serial_read_capture", new { captureId = current })).GetProperty("isError").GetBoolean());
        gui.Device.Generation = 3;
        foreach (var name in new[] { "serial_get_status", "serial_list_captures" })
            Assert.True((await remote.CallAsync(name, new { })).GetProperty("isError").GetBoolean());
        var doctor = (await remote.CallAsync("serial_doctor", new { })).GetProperty("structuredContent").GetProperty("data");
        Assert.False(doctor.TryGetProperty("gui", out _));
        Assert.Contains(doctor.GetProperty("warnings").EnumerateArray(), w => w.GetString() == "session_mismatch");
    }

    [Fact]
    public async Task SshLibraryDispatchRequiresConsentMatchingTabAndLiveSessionForEveryOperation()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var target = new SharedSerialSession(gui.InstanceId, "COM7", 1, true);
        await using var share = await McpSession.StartAsync(gui.InstanceId, share: target);
        await using var legacy = await McpSession.StartAsync(gui.InstanceId, share: target with { IncludeLibrary = false });
        await using var read = await McpSession.StartAsync(gui.InstanceId, readOnly: true, share: target);
        var operations = new Dictionary<string, object>
        {
            ["serial_list_commands"] = new { },
            ["serial_event_stats"] = new { lastMinutes = 10 },
            ["serial_rule_list"] = new { mode = "terminal", sample = "ERR" },
            ["serial_command_apply"] = new { changes = new[] { new { op = "add", name = "f", txMode = "hex", command = "AA FF" } } },
            ["serial_rule_apply"] = new { changes = new[] { new { op = "add", mode = "hex", keyword = "AA FF" } } },
            ["serial_command_run"] = new { name = "Frame", revision = new string('a', 64), requestId = "frame-1", durationMs = 0 }
        };
        var inspect = operations.Keys.Take(3).ToArray();
        foreach (var (worker, canRead, canEdit) in new[] { (legacy, false, false), (read, true, false), (share, true, true) })
        {
            var caps = (await worker.CallAsync("serial_get_capabilities", new { })).GetProperty("structuredContent").GetProperty("data");
            Assert.Equal(canRead, caps.GetProperty("shareLibrary").GetBoolean());
            var tools = caps.GetProperty("tools").EnumerateArray().ToDictionary(t => t.String("name")!);
            var status = (await worker.CallAsync("serial_get_status", new { })).GetProperty("structuredContent").GetProperty("data");
            Assert.Equal(canRead, status.GetProperty("shareLibrary").GetBoolean());
            Assert.Equal(worker == read, status.GetProperty("readOnly").GetBoolean());
            Assert.DoesNotContain("serial_disconnect", tools.Keys);
            foreach (var (name, fields) in operations)
            {
                var allowed = inspect.Contains(name) ? canRead : canEdit;
                Assert.Equal(allowed, tools.ContainsKey(name));
                if (allowed)
                {
                    var required = tools[name].GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray();
                    foreach (var key in new[] { "instanceId", "port", "sessionGeneration" }) Assert.Contains(key, required);
                }
                var args = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(fields))!;
                foreach (var (instance, port, generation) in new[] { ("other", "COM7", 1), (gui.InstanceId, "COM8", 1), (gui.InstanceId, "COM7", 2) })
                {
                    args["instanceId"] = instance;
                    args["port"] = port;
                    args["sessionGeneration"] = generation;
                    Assert.True((await worker.CallAsync(name, args)).GetProperty("isError").GetBoolean());
                }
                args["sessionGeneration"] = 1;
                Assert.Equal(!allowed, (await worker.CallAsync(name, args)).GetProperty("isError").GetBoolean());
                args.Remove("instanceId");
                Assert.True((await worker.CallAsync(name, args)).GetProperty("isError").GetBoolean());
            }
        }
        Assert.Equal(1, gui.Device.SendCount);
        Assert.Equal(new byte[] { 0, 170, 255 }, gui.Device.LastTx);
        gui.Device.Generation = 2;
        foreach (var (name, fields) in operations)
        {
            var args = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(fields))!;
            args["instanceId"] = gui.InstanceId;
            args["port"] = "COM7";
            args["sessionGeneration"] = 1;
            var result = (await share.CallAsync(name, args)).GetProperty("structuredContent");
            Assert.Equal("session_mismatch", result.GetProperty("error").String("code"));
        }
        Assert.Equal(1, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public async Task FullSshRequiresSeparateConsentAndPinsEveryControlAndHistoryRequest()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var start = SerialAgent.Worker(Path.Combine(Path.GetTempPath(), "serialctl.exe"),
            new(gui.InstanceId, "COM7", 1, false, true, true));
        var options = CliOptions.Parse("mcp", start.ArgumentList.Skip(1).ToArray());
        var full = SharedSerialSession.Parse(options)!;
        Assert.True(full.FullControl);
        Assert.True(full.IncludeLibrary);
        Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(CliOptions.Parse("mcp", ["--share-full"])));
        Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(CliOptions.Parse("mcp",
            ["--share-full", "--instance", gui.InstanceId, "--read-only"])));
        await using var worker = await McpSession.StartAsync(gui.InstanceId, share: full);
        async Task<JsonElement> Call(string name, object args) => (await worker.CallAsync("serial_" + name, args)).GetProperty("structuredContent");
        var instanceId = gui.InstanceId;
        var old = new { instanceId, port = "COM7", sessionGeneration = 1 };
        var status = (await Call("get_status", new { })).GetProperty("data");
        Assert.True(status.GetProperty("fullControl").GetBoolean());
        var captured = await Call("capture_rx", new { instanceId, port = "COM7", sessionGeneration = 1, requestId = "one", durationMs = 0 });
        var captureId = captured.GetProperty("data").GetProperty("capture").String("captureId");
        var report = await Call("export_report", new { instanceId, port = "COM7", sessionGeneration = 1, captureId });
        Assert.True(report.GetProperty("success").GetBoolean());
        Assert.DoesNotContain("rawFile", report.GetRawText());
        Assert.False((await Call("cancel_capture", old)).GetProperty("success").GetBoolean());
        Assert.False((await Call("configure", new { instanceId, port = "COM7", baudRate = 9600 })).GetProperty("success").GetBoolean());
        Assert.False((await Call("set_control_line", new { instanceId = "other", port = "COM7", sessionGeneration = 1, line = "dtr", enabled = true })).GetProperty("success").GetBoolean());
        gui.Device.Generation = 2;
        foreach (var op in new[] { "read_capture", "read_live", "export_report" })
            Assert.Equal("capture_not_found", (await Call(op, new { instanceId, port = "COM7", sessionGeneration = 2, captureId })).GetProperty("error").String("code"));
        Assert.Equal("session_mismatch", (await Call("disconnect", old)).GetProperty("error").String("code"));
        Assert.Equal("session_mismatch", (await Call("connect", new { instanceId, port = "COM9", sessionGeneration = 1, baudRate = 57600 })).GetProperty("error").String("code"));
        Assert.Equal("session_mismatch", (await Call("set_mode", new { instanceId, port = "COM7", sessionGeneration = 1, mode = "hex" })).GetProperty("error").String("code"));
        Assert.Equal("session_mismatch", (await Call("configure", new { instanceId, port = "COM7", sessionGeneration = 1, baudRate = 9600 })).GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.DisconnectCount);
        Assert.Equal(115200, gui.Device.SharedBaudRate);
        var current = (await Call("get_status", new { })).GetProperty("data");
        Assert.Equal(2, current.Integer("sessionGeneration", 0));
        Assert.True((await Call("set_control_line", new { instanceId, port = "COM7", sessionGeneration = 2, line = "dtr", enabled = true })).GetProperty("success").GetBoolean());
        Assert.True((await Call("disconnect", new { instanceId, port = "COM7", sessionGeneration = 2 })).GetProperty("success").GetBoolean());
        Assert.Equal(1, gui.Device.DisconnectCount);
        Assert.Equal(0, gui.Device.SendCount);
    }

    [Fact]
    public async Task SshPermissionMatrixMatchesCliAndEveryAdvertisedTool()
    {
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "automation-compatibility.md"))
            .Where(line => line.StartsWith("| `serial_", StringComparison.Ordinal))
            .Select(line => line.Split('|').Select(field => field.Trim().Trim('`')).ToArray()).ToArray();
        Assert.NotEmpty(rows);
        var (exit, result) = await RunCliAsync("describe");
        Assert.Equal(0, exit);
        var cli = result.GetProperty("data");
        var local = cli.GetProperty("tools").EnumerateArray().Select(t => t.String("name")).Order().ToArray();
        Assert.Equal(local, rows.Select(row => row[1]).Order());
        foreach (var row in rows)
        {
            Assert.Contains(row[4], new[] { "O", "X" });
            if (row[1] is "serial_terminal_list" or "serial_terminal_read" or "serial_terminal_input")
            {
                Assert.Equal(row[2], row[3]);
                Assert.Equal("터미널 전용", row[5]);
            }
            else Assert.Contains(row[5], new[] { "기본", "송수신", "항목", "항목+송수신", "전체" });
            Assert.Contains(row[2].Split(" --")[0], cli.String("cliHelp"));
        }
        var basic = new SharedSerialSession("instance-test", "COM7", 3);
        var library = basic with { IncludeLibrary = true };
        var full = library with { FullControl = true };
        foreach (var (share, readOnly) in new (SharedSerialSession?, bool)[]
        {
            (null, true), (basic, true), (basic, false), (library, true), (library, false), (full, false)
        })
        {
            await using var worker = await McpSession.StartAsync(basic.InstanceId, readOnly: readOnly, share: share);
            var response = await worker.CallAsync("serial_get_capabilities", new { });
            var tools = response.GetProperty("structuredContent").GetProperty("data").GetProperty("tools").EnumerateArray().ToArray();
            var expected = rows.Where(row => (!readOnly || row[4] == "O") &&
                (share is null || share.FullControl && row[5] != "터미널 전용" || row[5] is "기본" or "송수신" ||
                    share.IncludeLibrary && row[5] is "항목" or "항목+송수신")).Select(row => row[1]).Order();
            Assert.Equal(expected, tools.Select(t => t.String("name")).Order());
            if (share != full) continue;
            foreach (var tool in tools)
            {
                var name = tool.String("name");
                if (name is "serial_get_capabilities" or "serial_doctor" or "serial_list_instances" or "serial_get_status"
                    or "serial_list_ports" or "serial_modbus_build" or "serial_modbus_decode") continue;
                var required = tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(v => v.GetString()).ToArray();
                foreach (var pin in new[] { "instanceId", "port", "sessionGeneration" }) Assert.Contains(pin, required);
                if (name is "serial_capture_rx" or "serial_send" or "serial_send_and_capture" or "serial_command_run"
                    or "serial_modbus_read" or "serial_modbus_write" or "serial_cancel_capture") Assert.Contains("requestId", required);
            }
        }
    }

    [Fact]
    public void SshWorkerHasNoShellOrUnscopedFallback()
    {
        var start = SerialAgent.Worker(Path.Combine(Path.GetTempPath(), "test folder", "serialctl.exe"),
            new SerialAgentTarget("instance-1", "COM7", 42, true));
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow && start.RedirectStandardInput && start.RedirectStandardOutput);
        var args = CliOptions.Parse("mcp", start.ArgumentList.Skip(1).ToArray());
        Assert.Equal(new SharedSerialSession("instance-1", "COM7", 42), SharedSerialSession.Parse(args));
        Assert.Equal("true", args["read-only"]);
        foreach (var key in new[] { "instance", "share-port", "share-generation" })
        {
            var copy = new Dictionary<string, string>(args);
            copy.Remove(key);
            Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(copy));
        }
        Assert.StartsWith("sh -c '", SerialAgent.Bootstrap());
        Assert.Contains(" serial-monitor-relay -I -u -c 'CLIENT_SOURCE = ", SerialAgent.Bootstrap());
        Assert.Null(SharedSerialSession.Parse(new Dictionary<string, string> { ["instance"] = "optional" }));
        var extended = SerialAgent.Worker(start.FileName, new("instance-1", "COM7", 42, false, true));
        var flags = CliOptions.Parse("mcp", extended.ArgumentList.Skip(1).ToArray());
        Assert.Equal(new SharedSerialSession("instance-1", "COM7", 42, true), SharedSerialSession.Parse(flags));
        Assert.DoesNotContain("read-only", flags.Keys);
        Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(CliOptions.Parse("mcp", ["--share-library"])));
    }
}

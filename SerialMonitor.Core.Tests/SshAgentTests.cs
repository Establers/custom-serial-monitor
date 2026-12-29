using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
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
        Assert.StartsWith("python3 -I -u -c '", SerialAgent.Bootstrap());
        Assert.Null(SharedSerialSession.Parse(new Dictionary<string, string> { ["instance"] = "optional" }));
    }
}

using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SshShareLimitsDiscoveryAndDispatchToTheSharedTab(bool readOnly)
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var other = await SimulatedGui.StartAsync();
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
        Assert.Equal(gui.InstanceId, Assert.Single(list.EnumerateArray()).String("instanceId"));
        var doctor = (await Call("doctor", new { })).GetProperty("data");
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
        var allowed = await Call("send_and_capture", new { command = "status", requestId = "one", durationMs = 0 });
        Assert.Equal(!readOnly, allowed.GetProperty("success").GetBoolean());
        Assert.Equal(readOnly ? 0 : 1, gui.Device.SendCount);
    }

    [Fact]
    public async Task SshShareNeverFollowsAReconnectedPort()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var share = new SharedSerialSession(gui.InstanceId, "COM7", 2);
        await using var mcp = await McpSession.StartAsync(gui.InstanceId, share: share);
        var result = await mcp.CallAsync("serial_send_and_capture", new { command = "status", requestId = "old" });
        Assert.Equal("session_mismatch", result.GetProperty("structuredContent").GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);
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

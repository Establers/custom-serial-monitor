using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalOnlySshWorkerCannotRetargetOrControlSerial(bool readOnly)
    {
        var id = "instance-" + Guid.NewGuid().ToString("N");
        var target = SerialAgentTarget.Terminal(id, readOnly);
        var worker = SerialAgent.Worker("serialctl.exe", target);
        var flags = CliOptions.Parse("mcp", worker.ArgumentList.Skip(1).ToArray());
        var share = SharedSerialSession.Parse(flags)!;
        Assert.True(share.TerminalOnly);
        Assert.Equal(id, share.InstanceId);
        Assert.Equal(readOnly, flags.ContainsKey("read-only"));
        foreach (var other in new[] { "share-port", "share-generation", "share-library", "share-full" })
            Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(new Dictionary<string, string>(flags) { [other] = "true" }));
        Assert.Throws<ArgumentException>(() => SerialAgent.Worker("serialctl.exe", target with { FullControl = true }));
        Assert.Throws<ArgumentException>(() => SharedSerialSession.Parse(new Dictionary<string, string> { ["share-terminal"] = "true" }));
        await using var server = await McpSession.StartAsync(id, readOnly: readOnly, share: share);
        var caps = (await server.CallAsync("serial_get_capabilities", new { summary = true }))
            .GetProperty("structuredContent").GetProperty("data");
        var expected = new List<string> { "serial_get_capabilities", "serial_terminal_list", "serial_terminal_read" };
        Assert.Equal(server.Instructions, caps.String("guidance"));
        Assert.Contains("serial_terminal_read", server.Instructions);
        Assert.DoesNotContain("serial_list_captures", server.Instructions);
        Assert.Equal(!readOnly, server.Instructions.Contains("serial_terminal_input", StringComparison.Ordinal));
        if (!readOnly) expected.Add("serial_terminal_input");
        Assert.Equal(expected, caps.GetProperty("toolNames").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains("ssh-terminal-control", caps.GetProperty("features").EnumerateArray().Select(x => x.GetString()));
        Assert.True((await server.CallAsync("serial_get_status", new { })).GetProperty("isError").GetBoolean());
        Assert.True((await server.CallAsync("serial_list_instances", new { })).GetProperty("isError").GetBoolean());
        var denied = await server.CallAsync("serial_terminal_read", new { terminalId = "instance-" + Guid.NewGuid().ToString("N") });
        Assert.Equal("permission_denied", denied.GetProperty("structuredContent").GetProperty("error").String("code"));
    }

    [Fact]
    public async Task TerminalToolsAreLocalAndRespectReadOnlyEvenWhenInvokedDirectly()
    {
        const string id = "instance-00000000000000000000000000000001";
        await using var local = await McpSession.StartAsync(id);
        await using var inspect = await McpSession.StartAsync(id, readOnly: true);
        await using var shared = await McpSession.StartAsync(id, share: new(id, "COM7", 2));
        await using var full = await McpSession.StartAsync(id, share: new(id, "", 0, true, true));
        foreach (var server in new[] { local, inspect, shared, full })
        {
            var caps = (await server.CallAsync("serial_get_capabilities", new { summary = true }))
                .GetProperty("structuredContent").GetProperty("data");
            var names = caps.GetProperty("toolNames").EnumerateArray().Select(x => x.GetString()).ToArray();
            Assert.Equal(server == local || server == inspect, names.Contains("serial_terminal_list"));
            Assert.Equal(server == local || server == inspect, names.Contains("serial_terminal_read"));
            Assert.Equal(server == local, names.Contains("serial_terminal_input"));
            if (server == local) continue;
            var result = await server.CallAsync("serial_terminal_input", new
            {
                terminalId = id, revision = Guid.NewGuid().ToString("N"), requestId = "one", key = "Enter"
            });
            Assert.True(result.GetProperty("isError").GetBoolean());
            if (server != inspect)
                Assert.True((await server.CallAsync("serial_terminal_list", new { })).GetProperty("isError").GetBoolean());
        }
    }

    [Fact]
    public async Task TerminalCliRequiresExplicitFreshTargetAndSingleLine()
    {
        var id = "instance-" + Guid.NewGuid().ToString("N");
        var revision = Guid.NewGuid().ToString("N");
        var (code, response) = await RunCliAsync("terminal", "read", "--terminal", id);
        Assert.NotEqual(0, code);
        Assert.Equal("terminal_not_found", response.GetProperty("error").String("code"));
        foreach (var values in new[] { new[] { "--text", "a\rb" }, ["--key", "Undefined"], ["--enter"],
            ["--key", "Up", "--text", "x"], ["--text", "\u001b[A"], ["--text", "a\nb"] })
        {
            var result = await RunCliAsync(["terminal", "input", "--terminal", id, "--revision", revision,
                "--request-id", "once", .. values]);
            Assert.False(result.Result.GetProperty("success").GetBoolean());
            Assert.Equal("invalid_argument", result.Result.GetProperty("error").String("code"));
        }
    }
}

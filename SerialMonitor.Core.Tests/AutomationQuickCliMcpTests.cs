using System.Text;
using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Fact]
    public async Task InteractiveListIsSafeForLegacyReplayAcrossCliAndSharedMcp()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var instanceId = gui.InstanceId;
        var (exit, response) = await RunCliAsync("quick", "list", "--instance", instanceId, "--name", "Interactive");
        Assert.Equal(0, exit);
        var page = response.GetProperty("data");
        var entry = Assert.Single(page.GetProperty("commands").EnumerateArray());
        Assert.Equal("", entry.String("command"));
        Assert.True(entry.GetProperty("requiresInput").GetBoolean());
        Assert.Equal("set fan {RPM}", entry.String("template"));

        await using var local = await McpSession.StartAsync(instanceId);
        await using var remote = await McpSession.StartAsync(instanceId, share: new(instanceId, "COM7", 1, true));
        await using var full = await McpSession.StartAsync(instanceId, share: new(instanceId, "", 0, true, true));
        foreach (var mcp in new[] { local, remote, full })
        {
            object filter = mcp == local ? new { name = "Interactive" }
                : new { instanceId, port = "COM7", sessionGeneration = 1, name = "Interactive" };
            var listed = await mcp.CallAsync("serial_list_commands", filter);
            var data = listed.GetProperty("structuredContent").GetProperty("data");
            Assert.Equal(page.GetRawText(), data.GetRawText());
            var denied = await mcp.CallAsync("serial_command_run", new { instanceId, port = "COM7",
                sessionGeneration = 1, name = "Interactive", revision = data.String("revision"),
                requestId = Guid.NewGuid().ToString("N"), durationMs = 10 });
            var error = denied.GetProperty("structuredContent").GetProperty("error");
            Assert.Equal("command_requires_input", error.String("code"));
            Assert.Contains("Nothing was sent", error.String("message"));
        }
        Assert.Equal(0, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public void InteractiveTemplatesCountTowardWireAndPageLimits()
    {
        var args = JsonSerializer.SerializeToElement(new { });
        var text = new string('\u0001', 16384);
        var first = AutomationCommandPaging.Create(2, _ =>
            new AutomationSavedCommand("Example", text, "text", "none") { RequiresInput = true }, args);
        Assert.Empty(Assert.Single(first.Commands).Command);
        Assert.True(first.HasMore);
        Assert.Equal(1, first.NextOffset);
        Assert.Equal("definition_too_large", Assert.Throws<AutomationException>(() =>
            AutomationCommandPaging.Create(1, _ => new AutomationSavedCommand("Example", text + "x", "text", "none")
                { RequiresInput = true }, args)).Code);
    }

    [Fact]
    public async Task QuickRunCannotSendInteractiveTemplatesEvenWhenAnAdapterReturnsOne()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var revision = new string('a', 64);
        var (code, result) = await RunCliAsync("quick", "run", "--instance", gui.InstanceId, "--name", "Interactive",
            "--revision", revision, "--generation", "1", "--port", "COM7", "--request-id", Guid.NewGuid().ToString("N"),
            "--duration-ms", "10");
        Assert.NotEqual(0, code);
        Assert.Equal("command_requires_input", result.GetProperty("error").String("code"));
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var response = await mcp.CallAsync("serial_command_run", new { name = "Interactive", revision, port = "COM7",
            sessionGeneration = 1, requestId = Guid.NewGuid().ToString("N"), durationMs = 10 });
        Assert.Equal("command_requires_input", response.GetProperty("structuredContent").GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public async Task QuickChangesAndEventQueriesShareCliMcpArgumentsAndNeverTransmit()
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var (exit, add) = await RunCliAsync("quick", "add", "--instance", gui.InstanceId, "--name", "상태",
            "--group", "센서", "--text", "  status\t ", "--ending", "lf", "--shortcut", "Ctrl+1", "--dry-run");
        Assert.Equal(0, exit);
        var args = add.GetProperty("data").GetProperty("arguments");
        Assert.True(args.GetProperty("dryRun").GetBoolean());
        var change = args.GetProperty("changes")[0];
        Assert.Equal("  status\t ", change.String("command"));
        Assert.Equal("text", change.String("txMode"));
        Assert.Equal("lf", change.String("lineEnding"));
        Assert.Equal("센서", change.String("group"));
        var saved = await mcp.CallAsync("serial_command_apply", args);
        Assert.Equal(add.GetProperty("data").GetRawText(), saved.GetProperty("structuredContent").GetProperty("data").GetRawText());

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """
                [{"op":"add","name":"Header","command":"00 AA FF","txMode":"hex"},
                 {"op":"update","name":"Ping","rename":"Echo","group":"","shortcut":""},
                 {"op":"delete","name":"Old"}]
                """, new UTF8Encoding(true), TestContext.Current.CancellationToken);
            var (code, batch) = await RunCliAsync("quick", "apply", "--file", path, "--instance", gui.InstanceId);
            Assert.Equal(0, code);
            Assert.Equal(3, batch.GetProperty("data").GetProperty("arguments").GetProperty("changes").GetArrayLength());
        }
        finally { File.Delete(path); }

        var stats = await RunCliAsync("events", "stats", "--instance", gui.InstanceId, "--mode", "hex",
            "--port", "COM7", "--name", "Header", "--last-minutes", "10", "--limit", "1");
        Assert.Equal(0, stats.ExitCode);
        var filter = stats.Result.GetProperty("data").GetProperty("arguments");
        Assert.Equal(10, filter.Integer("lastMinutes", -1));
        await using var readOnly = await McpSession.StartAsync(gui.InstanceId, readOnly: true);
        var query = await readOnly.CallAsync("serial_event_stats", filter);
        Assert.False(query.GetProperty("isError").GetBoolean());
        Assert.Equal(0, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public async Task QuickRunSendsOnlyTheReviewedPayloadWithPortSessionAndRequestGuards()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var revision = new string('a', 64);
        var token = Guid.NewGuid().ToString("N");
        var (code, result) = await RunCliAsync("quick", "run", "--instance", gui.InstanceId,
            "--name", "Frame", "--revision", revision, "--generation", "1", "--port", "COM7",
            "--request-id", token, "--duration-ms", "10");
        Assert.Equal(0, code);
        Assert.Equal(token, result.GetProperty("data").GetProperty("capture").String("requestId"));
        Assert.Equal(new byte[] { 0, 0xaa, 0xff }, gui.Device.LastTx);
        Assert.Equal(1, gui.Device.SendCount);
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        async Task<JsonElement> Run(string port, int sessionGeneration) =>
            (await mcp.CallAsync("serial_command_run", new { name = "Echo", revision, port, sessionGeneration,
                requestId = Guid.NewGuid().ToString("N"), durationMs = 10 })).GetProperty("structuredContent");
        Assert.Equal("session_mismatch", (await Run("COM7", 2)).GetProperty("error").String("code"));
        Assert.Equal("port_mismatch", (await Run("COM8", 1)).GetProperty("error").String("code"));
        Assert.Equal(1, gui.Device.SendCount);
        Assert.True((await Run("COM7", 1)).GetProperty("success").GetBoolean());
        Assert.Equal(Encoding.UTF8.GetBytes("  한글  "), gui.Device.LastTx);
        Assert.Equal(2, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Theory]
    [InlineData("command_apply", """{"changes":[]}""")]
    [InlineData("command_apply", """{"changes":[{"op":"add","name":"x","command":"aa"}]}""")]
    [InlineData("command_apply", """{"changes":[{"op":"add","name":"x","command":"aa","txMode":"hex","lineEnding":"lf"}]}""")]
    [InlineData("command_apply", """{"changes":[{"op":"update","name":"x","shortcut":"F1","shortcut":"F2"}]}""")]
    [InlineData("command_apply", """{"changes":[{"op":"update","name":"x","group":null}]}""")]
    [InlineData("command_apply", """{"changes":[{"op":"delete","name":"x","group":"a"}]}""")]
    [InlineData("command_run", """{"name":"x","requestId":"a","port":"COM5","sessionGeneration":1}""")]
    [InlineData("command_run", """{"name":"x","command":"oops","txMode":"hex"}""")]
    [InlineData("event_stats", """{"lastMinutes":0}""")]
    [InlineData("event_stats", """{"mode":"text"}""")]
    [InlineData("event_stats", """{"reset":true}""")]
    public void QuickAndEventRequestsRejectUnsafeOrMalformedArguments(string operation, string json)
    {
        var error = Assert.Throws<AutomationException>(() =>
            AutomationArguments.Validate(operation, JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.Equal("invalid_argument", error.Code);
    }

    [Fact]
    public void QuickCliRejectsConflictingEncodingsAndUnexpectedFlags()
    {
        Assert.Throws<ArgumentException>(() => CliQuickInput.Parse(["add", "--text", "aa", "--hex", "aa"]));
        Assert.Throws<ArgumentException>(() => CliQuickInput.Parse(["delete", "--name", "A", "--group", "foo"]));
        Assert.Throws<ArgumentException>(() => CliQuickInput.Parse(["run", "--name", "A", "--text", "B"]));
        Assert.Throws<ArgumentException>(() => CliQuickInput.Parse(["update", "--dry-run=false"]));
    }
}

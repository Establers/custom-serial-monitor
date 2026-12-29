using System.Text;
using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Fact]
    public async Task RuleCliAndMcpReachTheSameReservedMutationWithoutSending()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var (code, add) = await RunCliAsync("rule", "add", "--mode", "terminal", "--keyword", " 경고 ",
            "--foreground", "Yellow", "--case-sensitive", "true", "--event", "false", "--priority", "-3",
            "--cooldown-seconds", "75", "--dry-run", "--instance", gui.InstanceId);
        Assert.Equal(0, code);
        var data = add.GetProperty("data");
        Assert.Equal("rule_apply", data.String("operation"));
        var args = data.GetProperty("arguments");
        Assert.True(args.GetProperty("dryRun").GetBoolean());
        var fields = args.GetProperty("changes")[0];
        Assert.Equal("add", fields.String("op"));
        Assert.Equal(" 경고 ", fields.String("keyword"));
        Assert.True(fields.GetProperty("caseSensitive").GetBoolean());
        Assert.False(fields.GetProperty("event").GetBoolean());
        Assert.Equal(-3, fields.Integer("priority", 0));
        Assert.Equal(75, fields.Integer("cooldownSeconds", 0));

        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var response = await mcp.CallAsync("serial_rule_apply", args);
        Assert.Equal(data.GetRawText(), response.GetProperty("structuredContent").GetProperty("data").GetRawText());
        var list = await RunCliAsync("rules", "list", "--mode", "hex", "--limit", "2", "--instance", gui.InstanceId);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal("rule_list", list.Result.GetProperty("data").String("operation"));
        var test = await RunCliAsync("rule", "test", "--mode", "hex", "--sample", "AA 55", "--direction", "tx", "--instance", gui.InstanceId);
        Assert.Equal(0, test.ExitCode);
        Assert.Equal("AA 55", test.Result.GetProperty("data").GetProperty("arguments").String("sample"));
        Assert.False(gui.Device.Reserved);
        Assert.Equal(0, gui.Device.SendCount);
        Assert.Equal(0, gui.Device.DisconnectCount);
    }

    [Fact]
    public async Task RuleTestsAreReadOnlyAndUnavailableOverAnSshShare()
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var read = await McpSession.StartAsync(gui.InstanceId, readOnly: true);
        var valid = await read.CallAsync("serial_rule_list", new { sample = "WARN", mode = "terminal" });
        Assert.False(valid.GetProperty("isError").GetBoolean());
        foreach (var invalid in new object[] { new { sample = "x" }, new { direction = "tx" },
            new { mode = "terminal", sample = "a\nb" }, new { mode = "hex", sample = "AA", direction = "both" } })
        {
            var result = await read.CallAsync("serial_rule_list", invalid);
            Assert.Equal("invalid_argument", result.GetProperty("structuredContent").GetProperty("error").String("code"));
        }
        await using var share = await McpSession.StartAsync(gui.InstanceId, share: new(gui.InstanceId, "COM7", 1));
        var summary = await share.CallAsync("serial_get_capabilities", new { summary = true });
        var names = summary.GetProperty("structuredContent").GetProperty("data").GetProperty("toolNames");
        Assert.DoesNotContain(names.EnumerateArray(), n => n.GetString()!.StartsWith("serial_rule_", StringComparison.Ordinal));
        Assert.Equal(0, gui.Device.SendCount);
    }

    [Fact]
    public async Task RuleBatchAcceptsUtf8BomAndRejectsCorruptOrOversizeInput()
    {
        var path = Path.GetTempFileName();
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var gui = await SimulatedGui.StartAsync();
            await File.WriteAllTextAsync(path, """
                [{"op":"add","mode":"hex","keyword":"DE AD","name":"헤더"},
                 {"op":"update","name":"temp","highlight":false},{"op":"delete","name":"old"}]
                """, new UTF8Encoding(true), token);
            var (code, batch) = await RunCliAsync("rule", "apply", "--file", path, "--instance", gui.InstanceId);
            Assert.Equal(0, code);
            var changes = batch.GetProperty("data").GetProperty("arguments").GetProperty("changes");
            Assert.Equal(3, changes.GetArrayLength());
            Assert.Equal("헤더", changes[0].String("name"));
            Assert.False(gui.Device.Reserved);
            await File.WriteAllBytesAsync(path, [0xff, 0x00], token);
            Assert.Throws<DecoderFallbackException>(() => CliRuleInput.Parse(["apply", "--file", path]));
            await File.WriteAllBytesAsync(path, new byte[AutomationRuleInput.MaxBytes + 1], token);
            Assert.Throws<ArgumentException>(() => CliRuleInput.Parse(["apply", "--file", path]));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("""{"changes":[]}""")]
    [InlineData("""{"changes":[{"op":"delete"}]}""")]
    [InlineData("""{"changes":[{"op":"delete","name":"x","enabled":true}]}""")]
    [InlineData("""{"changes":[{"op":"add","keyword":"x"}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r"}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","id":"22222222-2222-2222-2222-222222222222","enabled":true}]}""")]
    [InlineData("""{"changes":[{"op":"update","id":"bad","enabled":true}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","enabled":"false"}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","enabled":false,"enabled":true}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","cooldownSeconds":4}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","priority":1.5}]}""")]
    [InlineData("""{"changes":[{"op":"update","name":"r","background":"rainbow"}]}""")]
    [InlineData("""{"changes":[{"op":"add","mode":"terminal","keyword":"x","autoArm":true}]}""")]
    public void RuleChangesRejectInvalidFieldsAtThePublicBoundary(string json)
    {
        var error = Assert.Throws<AutomationException>(() =>
            AutomationArguments.Validate("rule_apply", JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.Equal("invalid_argument", error.Code);
    }

    [Fact]
    public void RuleShortcutsAndFileBatchesCannotAcceptMisplacedOptions()
    {
        var request = CliRuleInput.Parse(["disable", "--name", "Warn"]);
        var change = request.Arguments.GetProperty("changes")[0];
        Assert.Equal("update", change.String("op"));
        Assert.False(change.GetProperty("enabled").GetBoolean());
        Assert.Throws<ArgumentException>(() => CliRuleInput.Parse(["delete", "--name", "Warn", "--mode", "terminal"]));
        Assert.Throws<ArgumentException>(() => CliRuleInput.Parse(["apply", "--file", "x", "--name", "Warn"]));
        Assert.Throws<ArgumentException>(() => CliRuleInput.Parse(["add", "--keyword", "x", "--keyword", "y"]));
        Assert.Throws<ArgumentException>(() => CliRuleInput.Parse(["disable", "--name", "Warn", "--dry-run=false"]));
        var changes = Enumerable.Repeat(new { op = "delete", name = "test" }, 201);
        Assert.Throws<AutomationException>(() => AutomationArguments.Validate("rule_apply", JsonSerializer.SerializeToElement(new { changes })));
    }
}

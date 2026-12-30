using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Fact]
    public async Task DoctorInspectsTheSelectedGuiAndIdentifiesAnOlderContract()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var (code, result) = await RunCliAsync("doctor", "--instance", gui.InstanceId);
        Assert.Equal(0, code);
        var report = result.GetProperty("data");
        Assert.Equal(gui.InstanceId, report.String("instanceId"));
        Assert.True(Path.IsPathFullyQualified(report.String("cliPath")!));
        Assert.Equal("COM7", report.GetProperty("gui").String("port"));
        Assert.Contains("gui_features_unknown", report.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()));
        await using var mcp = await McpSession.StartAsync("instance-missing");
        var unknown = (await mcp.CallAsync("serial_doctor", new { })).GetProperty("structuredContent").GetProperty("data");
        Assert.Equal("instance_not_found", unknown.GetProperty("warnings")[0].GetString());
        Assert.Equal(0, gui.Device.SendCount);
    }

    [Fact]
    public async Task ReadOnlyCapabilitiesAndCallsUseTheSameAllowlist()
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var mcp = await McpSession.StartAsync(gui.InstanceId, readOnly: true);
        var metadata = (await mcp.CallAsync("serial_get_capabilities", new { })).GetProperty("structuredContent").GetProperty("data");
        Assert.True(metadata.GetProperty("readOnly").GetBoolean());
        var names = metadata.GetProperty("tools").EnumerateArray().Select(t => t.String("name")).ToArray();
        foreach (var tool in new[] { "serial_modbus_read", "serial_modbus_write", "serial_send", "serial_cancel_capture",
            "serial_connect", "serial_disconnect", "serial_capture_rx", "serial_sequence_start", "serial_sequence_save",
            "serial_sequence_cancel", "serial_set_mode", "serial_configure", "serial_set_control_line", "serial_sequence_delete",
            "serial_rule_apply", "serial_command_apply", "serial_command_run", "serial_reserve", "serial_release" })
        {
            Assert.DoesNotContain(tool, names);
            var rejection = await mcp.CallAsync(tool, new { command = "ignored" });
            Assert.Equal("read_only", rejection.GetProperty("structuredContent").GetProperty("error").String("code"));
        }
        Assert.Contains("serial_modbus_build", names);
        Assert.Contains("serial_rule_list", names);
        Assert.Contains("serial_list_commands", names);
        Assert.Contains("serial_event_stats", names);
        Assert.Contains("serial_reservation_status", names);
        Assert.False((await mcp.CallAsync("serial_get_status", new { })).GetProperty("isError").GetBoolean());
        Assert.Equal(0, gui.Device.SendCount);
        Assert.Equal(0, gui.Device.DisconnectCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public async Task SessionGuardRejectsStaleCliMcpAndSequenceRequestsBeforeTx()
    {
        await using var gui = await SimulatedGui.StartAsync();
        var (_, cli) = await RunCliAsync("send", "--instance", gui.InstanceId, "--text", "test", "--generation", "2");
        Assert.Equal("session_mismatch", cli.GetProperty("error").String("code"));
        var (_, sequence) = await RunCliAsync("sequence", "run", "--instance", gui.InstanceId, "--name", "absent", "--generation", "2");
        Assert.Equal("session_mismatch", sequence.GetProperty("error").String("code"));
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var result = await mcp.CallAsync("serial_modbus_read", new { sessionGeneration = 2, port = "COM7", unitId = 1, function = 3, address = 0, quantity = 1 });
        Assert.Equal("session_mismatch", result.GetProperty("structuredContent").GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
    }

    [Fact]
    public async Task OnlyTheNamedOperationCanBeCanceledAndItsLivePagesRemainReadable()
    {
        await using var gui = await SimulatedGui.StartAsync();
        gui.Device.ResponseOverride = Encoding.UTF8.GetBytes("가🙂done");
        await using var owner = await McpSession.StartAsync(gui.InstanceId);
        await using var other = await McpSession.StartAsync(gui.InstanceId);
        var pending = owner.CallAsync("serial_send_and_capture", new { command = "test", requestId = "B",
            durationMs = 30000, sessionGeneration = 1 });
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (gui.Device.SendCount == 0) await Task.Delay(10, deadline.Token);
            var (_, a) = await RunCliAsync("captures", "--request-id", "A", "--instance", gui.InstanceId);
            Assert.False(a.GetProperty("data").GetProperty("captureInProgress").GetBoolean());
            Assert.False(a.GetProperty("data").TryGetProperty("activeCaptureId", out _));
            var wrong = await other.CallAsync("serial_cancel_capture", new { requestId = "A" });
            Assert.False(wrong.GetProperty("structuredContent").GetProperty("data").GetProperty("canceled").GetBoolean());
            Assert.False(pending.IsCompleted);
            var b = (await other.CallAsync("serial_list_captures", new { requestId = "B" })).GetProperty("structuredContent").GetProperty("data");
            var captureId = b.String("activeCaptureId")!;
            Assert.Equal("B", b.String("activeRequestId"));
            var live = await other.CallAsync("serial_read_live", new { captureId, format = "text", limit = 4 });
            var page = live.GetProperty("structuredContent").GetProperty("data").GetProperty("page");
            Assert.Equal("가", page.String("text"));
            Assert.Equal(3, page.Integer("nextOffset", 0));
            var (_, second) = await RunCliAsync("live", "--instance", gui.InstanceId, "--capture", captureId, "--format", "text", "--offset", "3");
            Assert.Equal("🙂done", second.GetProperty("data").GetProperty("page").String("text"));
            var (_, canceled) = await RunCliAsync("cancel", "--instance", gui.InstanceId, "--request-id", "B");
            Assert.True(canceled.GetProperty("data").GetProperty("canceled").GetBoolean());
            var result = (await pending).GetProperty("structuredContent");
            Assert.Equal("canceled", result.GetProperty("error").String("code"));
            Assert.Equal("sent", result.GetProperty("data").GetProperty("capture").String("sendStatus"));
            var final = (await other.CallAsync("serial_read_live", new { captureId })).GetProperty("structuredContent").GetProperty("data");
            Assert.False(final.GetProperty("captureInProgress").GetBoolean());
            Assert.Equal(Convert.ToHexString(gui.Device.ResponseOverride), final.GetProperty("page").String("text"));
            Assert.Equal(1, gui.Device.SendCount);
        }
        finally
        {
            if (!pending.IsCompleted) await other.CallAsync("serial_cancel_capture", new { requestId = "B" });
        }
    }

    [Fact]
    public async Task VerifiedModbusReplyAndReportUseOneTxAndNeverOverwriteExistingFiles()
    {
        await using var gui = await SimulatedGui.StartAsync();
        gui.Device.ResponseOverride = Convert.FromHexString("010302002A399B");
        var (code, response) = await RunCliAsync("modbus", "read", "--instance", gui.InstanceId, "--port", "COM7",
            "--unit", "1", "--function", "3", "--address", "0", "--quantity", "1", "--generation", "1",
            "--duration-ms", "5", "--request-id", "one");
        Assert.True(code == 0, response.ToString());
        Assert.Equal(42, response.GetProperty("data").GetProperty("response").GetProperty("values")[0].GetInt32());
        Assert.Equal("010300000001840A", Convert.ToHexString(gui.Device.LastTx));
        var captureId = response.GetProperty("data").GetProperty("capture").String("captureId")!;
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var report = (await mcp.CallAsync("serial_export_report", new { captureId })).GetProperty("structuredContent").GetProperty("data");
        Assert.Equal(1, report.GetProperty("summary").Integer("sent", 0));
        var path = Path.Combine(Path.GetTempPath(), $"serial-{Guid.NewGuid():N}.json");
        try
        {
            string[] args = ["export", "--capture", captureId, "--instance", gui.InstanceId, "--out", path];
            Assert.Equal(0, (await RunCliAsync(args)).ExitCode);
            var original = await File.ReadAllTextAsync(path);
            Assert.Equal("one", JsonSerializer.Deserialize<JsonElement>(original).GetProperty("capture").String("requestId"));
            Assert.Equal(1, (await RunCliAsync(args)).ExitCode);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
        Assert.Equal(1, gui.Device.SendCount);
    }
}

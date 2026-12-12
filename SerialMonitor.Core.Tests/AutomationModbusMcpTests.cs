using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Theory]
    [InlineData("0110000100021008", null)]
    [InlineData("019002CDC1", "modbus_exception")]
    [InlineData("01100001000210FF", "modbus_crc_error")]
    public async Task ModbusMcpWriteRequiresConfirmationAndPreservesFragmentedRxWithoutRetry(string rx, string? error)
    {
        await using var gui = await SimulatedGui.StartAsync();
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        gui.Device.ResponseOverride = Convert.FromHexString(rx);
        var args = new
        {
            unitId = 1, function = 16, address = 1, values = new[] { 10, 258 },
            port = "COM7", sessionGeneration = 1, requestId = "write-test", durationMs = 5, confirm = false
        };
        var refused = await mcp.CallAsync("serial_modbus_write", args);
        Assert.Equal("invalid_argument", refused.GetProperty("structuredContent").GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);

        var result = await mcp.CallAsync("serial_modbus_write", args with { confirm = true });
        var content = result.GetProperty("structuredContent");
        Assert.Equal(error is not null, result.GetProperty("isError").GetBoolean());
        Assert.Equal(error is null, content.GetProperty("success").GetBoolean());
        if (error is not null) Assert.Equal(error, content.GetProperty("error").String("code"));
        var data = content.GetProperty("data");
        Assert.Equal(1, gui.Device.SendCount);
        Assert.False(gui.Device.Reserved);
        Assert.Equal("01100001000204000A01029230", Convert.ToHexString(gui.Device.LastTx));
        Assert.Equal("sent", data.GetProperty("capture").String("sendStatus"));
        Assert.Equal("write-test", data.GetProperty("capture").String("requestId"));
        Assert.Equal(rx, data.GetProperty("page").String("text"));
        Assert.Equal(rx, data.GetProperty("response").String("hex"));
    }
}

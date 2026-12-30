using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed class AutomationAccessTests
{
    [Fact]
    public async Task BothPipesEnforceScopeBeforeDispatchAndHistoryIsBoundedAndRedacted()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var device = new Device();
            var access = new AutomationAccess { Scope = AutomationScope.ReadOnly };
            await using var captures = new RxCaptureService(root.FullName);
            await using var controller = new AutomationController(device, captures, access);
            await using var host = new AutomationPipeHost("instance-" + Guid.NewGuid().ToString("N"),
                controller.HandleAsync, _ => { }, root.FullName);
            host.Start();
            var token = TestContext.Current.CancellationToken;
            Task<AutomationResponse> Call(string op) => AutomationPipeClient.CallAsync(host.Instance, op, new { }, token);
            Assert.True((await Call("status")).Success);
            foreach (var op in new[] { "connect", "disconnect", "set_mode", "configure", "set_control_line",
                "sequence_start", "sequence_cancel", "sequence_save", "sequence_delete", "modbus_read",
                "modbus_write", "capture_rx", "cancel_capture", "send", "send_and_capture", "rule_apply", "command_apply", "command_run" })
                Assert.Equal("permission_denied", (await Call(op)).Error?.Code);
            Assert.Equal(1, device.Calls);
            Assert.True((await Call("rule_list")).Success);
            Assert.True((await Call("event_stats")).Success);
            Assert.True((await Call("list_commands")).Success);
            access.Scope = AutomationScope.Blocked;
            Assert.Equal("permission_denied", (await Call("rule_list")).Error?.Code);
            Assert.Equal("permission_denied", (await Call("event_stats")).Error?.Code);
            Assert.Equal("permission_denied", (await Call("status")).Error?.Code);
            access.Scope = AutomationScope.Receive;
            Assert.Equal("permission_denied", (await Call("rule_apply")).Error?.Code);
            Assert.Equal("permission_denied", (await Call("command_apply")).Error?.Code);
            Assert.Equal("permission_denied", (await Call("command_run")).Error?.Code);
            Assert.True((await Call("cancel_capture")).Success);
            Assert.Equal("permission_denied", (await Call("send")).Error?.Code);
            for (int i = 0; i < 35; i++) await Call("status");
            await Call("secret-operation");
            await Call("ports");
            await AutomationPipeClient.CallAsync(host.Instance, "send", new { command = "secret-payload" }, token);
            var history = access.Recent();
            Assert.Equal(30, history.Length);
            Assert.Equal("permission_denied", history[0].Failure);
            Assert.Equal("operation_failed", history[1].Failure);
            Assert.Equal("unknown", history[2].Operation);
            Assert.DoesNotContain("secret", JsonSerializer.Serialize(history));
            Assert.Equal(0, access.ActiveRequests);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task TighteningScopeDuringReservationPreventsMutationAndStillReleases()
    {
        var access = new AutomationAccess();
        var device = new Device { OnReserve = () => access.Scope = AutomationScope.ReadOnly };
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using var captures = new RxCaptureService(root.FullName);
            await using var controller = new AutomationController(device, captures, access);
            var result = await controller.HandleAsync(new("disconnect", JsonSerializer.SerializeToElement(new { })),
                TestContext.Current.CancellationToken);
            Assert.Equal("permission_denied", result.Error?.Code);
            Assert.Equal(2, device.Calls);
            Assert.True(device.Released);
        }
        finally { root.Delete(true); }
    }

    private sealed class Device : IAutomationDevice
    {
        public int Calls;
        public bool Released;
        public Action? OnReserve;
        public CaptureConnection Connection => new(false, 1, 0);
        public Task<object> InvokeAsync(string operation, JsonElement arguments, CancellationToken token)
        {
            Calls++;
            if (operation == "ports") throw new AutomationException("secret-code", "secret-message");
            if (operation == "reserve") OnReserve?.Invoke();
            if (operation == "release") Released = true;
            return Task.FromResult<object>(new { secret = "secret-result" });
        }
    }
}

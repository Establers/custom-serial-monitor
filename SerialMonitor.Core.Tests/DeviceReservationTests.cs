using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    private sealed class ReservationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ReservationGroupIsAtomicExpiresAndCannotBeReleasedDuringUse()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new ReservationClock();
            var a = new DeviceReservations(folder.FullName, "tab-a", clock);
            var b = new DeviceReservations(folder.FullName, "tab-b", clock);
            var state = new AutomationDeviceState(true, "COM7", 115200, 4, "Utf8", 0, false, null);
            async Task<JsonElement> Call(DeviceReservations service, string op, object parameters, string port = "COM7") =>
                JsonSerializer.SerializeToElement(await service.ManageAsync(op, JsonSerializer.SerializeToElement(parameters),
                    state with { Port = port }, token));
            var group = new { port = "COM7", ttlSeconds = 2, additionalPorts = new[] { "COM8" } };
            var id = (await Call(a, "reserve_device", group)).String("reservationId")!;
            Assert.DoesNotContain(id, await File.ReadAllTextAsync(Path.Combine(folder.FullName, "leases.json"), token));
            var conflict = await Assert.ThrowsAsync<AutomationException>(() => Call(b, "reserve_device",
                new { port = "COM9", additionalPorts = new[] { "com8" } }, "COM9"));
            Assert.Equal("device_reserved", conflict.Code);
            Assert.False((await Call(b, "reservation_status", new { port = "COM9" }, "COM9")).GetProperty("reserved").GetBoolean());
            var owner = new { port = "COM7", reservationId = id };
            Assert.Equal("reservation_mismatch", (await Assert.ThrowsAsync<AutomationException>(() =>
                Call(b, "release_device", owner))).Code);
            using (await b.EnterAsync("send", JsonSerializer.SerializeToElement(owner), state with { Port = "COM8" }, token))
            {
                Assert.Equal("busy", (await Assert.ThrowsAsync<AutomationException>(() => Call(a, "release_device", owner))).Code);
                clock.Now = clock.Now.AddSeconds(3);
                await Assert.ThrowsAsync<AutomationException>(() => Call(b, "reserve_device", group));
            }
            await Assert.ThrowsAsync<AutomationException>(() => Call(a, "reserve_device", owner));
            var next = await Call(b, "reserve_device", group);
            Assert.NotEqual(id, next.String("reservationId"));
            await Assert.ThrowsAsync<AutomationException>(() => a.EnterAsync("send", JsonSerializer.SerializeToElement(owner), state, token));
            await Assert.ThrowsAsync<AutomationException>(() => Call(a, "reserve_device", new { port = "COM7", sessionGeneration = 3 }));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task ReservationIgnoresUnlockedMarkersAfterRestartButHonorsLiveHandles()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new ReservationClock();
            var service = new DeviceReservations(folder.FullName, "test-tab", clock);
            var state = new AutomationDeviceState(true, "COM7", 115200, 1, "Utf8", 0, false, null);
            var args = JsonSerializer.SerializeToElement(new { port = "COM7", ttlSeconds = 1 });
            async Task<JsonElement> Call(string op) =>
                JsonSerializer.SerializeToElement(await service.ManageAsync(op, args, state, token));
            var firstId = (await Call("reserve_device")).String("reservationId");
            var owner = JsonSerializer.SerializeToElement(new { reservationId = firstId });
            string[] markers;
            using (await service.EnterAsync("send", owner, state, token))
            {
                markers = Directory.GetFiles(folder.FullName, "*.active");
                Assert.Equal(2, markers.Length);
                clock.Now = clock.Now.AddSeconds(2);
                Assert.True((await Call("reservation_status")).GetProperty("inUse").GetBoolean());
                await Assert.ThrowsAsync<AutomationException>(() => Call("reserve_device"));
            }

            // Simulate empty files left behind when the OS did not finish delete-on-close.
            foreach (var marker in markers) await File.WriteAllBytesAsync(marker, [], token);
            var status = await Call("reservation_status");
            Assert.False(status.GetProperty("reserved").GetBoolean());
            Assert.False(status.GetProperty("inUse").GetBoolean());
            var next = (await Call("reserve_device")).String("reservationId");
            Assert.NotEqual(firstId, next);
            using (await service.EnterAsync("send", JsonSerializer.SerializeToElement(new { reservationId = next }), state, token))
                Assert.True((await Call("reservation_status")).GetProperty("inUse").GetBoolean());
            Assert.Empty(Directory.GetFiles(folder.FullName, "*.active"));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task ReservationRaceYieldsOneOwnerAndNoImplicitRenewal()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var state = new AutomationDeviceState(true, "COM7", 115200, 1, "Utf8", 0, false, null);
            var args = JsonSerializer.SerializeToElement(new { port = "com7" });
            async Task<bool> Reserve(int number)
            {
                var reservations = new DeviceReservations(folder.FullName, "tab-" + number);
                await Task.Yield();
                try { await reservations.ManageAsync("reserve_device", args, state, token); return true; }
                catch (AutomationException ex) when (ex.Code == "device_reserved") { return false; }
            }
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(Reserve));
            Assert.Single(results, success => success);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("text", "hello")]
    [InlineData("hex", "00 FF 80")]
    public async Task ReservationIsSharedAcrossCliMcpAndSshAndRejectsStaleTx(string txMode, string command)
    {
        await using var gui = await SimulatedGui.StartAsync(reservations: true);
        gui.Device.SharedInstanceId = gui.InstanceId;
        var pin = new { instanceId = gui.InstanceId, port = "COM7", sessionGeneration = 1 };
        await using var ssh = await McpSession.StartAsync(gui.InstanceId, share: new(gui.InstanceId, "", 0, true, true));
        await using var local = await McpSession.StartAsync(gui.InstanceId);
        await using var limited = await McpSession.StartAsync(gui.InstanceId, share: new(gui.InstanceId, "COM7", 1));
        async Task<JsonElement> Call(McpSession client, string name, object parameters) =>
            (await client.CallAsync("serial_" + name, parameters)).GetProperty("structuredContent");
        var response = await Call(ssh, "reserve", pin);
        var id = response.GetProperty("data").String("reservationId")!;
        Assert.DoesNotContain(id, (await Call(local, "reservation_status", pin)).GetRawText());
        Assert.Equal("permission_denied", (await Call(limited, "reserve", pin)).GetProperty("error").String("code"));
        Assert.Equal("device_reserved", (await Call(local, "send", new { command, txMode })).GetProperty("error").String("code"));
        Assert.Equal("device_reserved", (await Call(local, "disconnect", new { })).GetProperty("error").String("code"));
        var (_, denied) = await RunCliAsync("send", "--instance", gui.InstanceId, "--" + txMode, command);
        Assert.Equal("device_reserved", denied.GetProperty("error").String("code"));
        Assert.Equal(0, gui.Device.SendCount);
        Assert.Equal(0, gui.Device.DisconnectCount);
        var configured = await Call(ssh, "configure", new
        {
            pin.instanceId, pin.port, pin.sessionGeneration, reservationId = id, baudRate = 57600
        });
        Assert.True(configured.GetProperty("success").GetBoolean(), configured.GetRawText());
        Assert.Equal(57600, gui.Device.SharedBaudRate);
        Assert.Equal("device_reserved", (await Call(local, "configure", new { baudRate = 9600 })).GetProperty("error").String("code"));
        Assert.Equal(57600, gui.Device.SharedBaudRate);
        var (exit, _) = await RunCliAsync("send", "--instance", gui.InstanceId, "--" + txMode, command, "--reservation-id", id);
        Assert.Equal(0, exit);
        Assert.Equal(1, gui.Device.SendCount);
        var owner = new { pin.instanceId, pin.port, pin.sessionGeneration, reservationId = id };
        Assert.True((await Call(ssh, "reserve", owner)).GetProperty("data").GetProperty("renewed").GetBoolean());
        var waiting = Call(local, "reserve", new { port = "COM7", waitMs = 5000 });
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        Assert.True((await Call(ssh, "release", owner)).GetProperty("success").GetBoolean());
        var nextId = (await waiting).GetProperty("data").String("reservationId");
        Assert.NotNull(nextId);
        Assert.NotEqual(id, nextId);
        Assert.Equal("reservation_mismatch", (await Call(local, "send", new { command, txMode, reservationId = id }))
            .GetProperty("error").String("code"));
        Assert.Equal(1, gui.Device.SendCount);
    }
}

using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Fact]
    public async Task AutomationTabsStayDistinctAcrossCliAndMcpEvenWhenBlockedOrReordered()
    {
        var a = "instance-" + Guid.NewGuid().ToString("N");
        var b = "instance-" + Guid.NewGuid().ToString("N");
        var blocked = "instance-" + Guid.NewGuid().ToString("N");
        var active = a;
        var calls = new System.Collections.Concurrent.ConcurrentQueue<AutomationRequest>();
        AutomationPipeHost Tab(string id) => new(id, (request, _) =>
        {
            calls.Enqueue(request);
            var selected = id == Volatile.Read(ref active);
            return Task.FromResult(id == blocked
                ? AutomationResponse.Fail("permission_denied", "Blocked")
                : AutomationResponse.Ok(new AutomationDeviceState(true, "MOCK", 115200, 1, "Utf8", 0, false, null,
                    InstanceId: id, TabName: "센서", TabNumber: selected ? 1 : 2, IsActiveTab: selected)));
        }, _ => { }, supportsTabStatus: true);
        await using var first = Tab(a);
        await using var second = Tab(b);
        await using var third = Tab(blocked);
        await using var legacy = await SimulatedGui.StartAsync();
        first.Start();
        second.Start();
        third.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (AutomationDiscovery.List().Count(i => i.InstanceId == a || i.InstanceId == b || i.InstanceId == blocked) != 3)
            await Task.Delay(10, timeout.Token);

        void CheckRows(JsonElement result, string activeId)
        {
            var rows = result.GetProperty("data").GetProperty("instances").EnumerateArray().ToArray();
            JsonElement Find(string id) => Assert.Single(rows, row => row.String("instanceId") == id);
            foreach (var id in new[] { a, b })
            {
                var row = Find(id);
                Assert.Equal(Environment.ProcessId, row.GetProperty("processId").GetInt32());
                Assert.Equal("센서", row.String("tabName"));
                Assert.Equal("MOCK", row.String("port"));
                Assert.True(row.GetProperty("connected").GetBoolean());
                Assert.Equal(id == activeId, row.GetProperty("isActiveTab").GetBoolean());
                Assert.Equal(id == activeId ? 1 : 2, row.GetProperty("tabNumber").GetInt32());
            }
            Assert.Equal("permission_denied", Find(blocked).String("statusError"));
            Assert.False(Find(blocked).TryGetProperty("port", out _));
            Assert.False(Find(blocked).TryGetProperty("tabName", out _));
            Assert.False(Find(legacy.InstanceId).TryGetProperty("connected", out _));
        }

        var (code, list) = await RunCliAsync("instances");
        Assert.Equal(0, code);
        CheckRows(list, a);
        var (_, ambiguous) = await RunCliAsync("status");
        Assert.Equal("instance_required", ambiguous.GetProperty("error").String("code"));
        Volatile.Write(ref active, b);
        await using var mcp = await McpSession.StartAsync(a, readOnly: true);
        CheckRows((await mcp.CallAsync("serial_list_instances", new { })).GetProperty("structuredContent"), b);
        var pinned = (await mcp.CallAsync("serial_get_status", new { })).GetProperty("structuredContent").GetProperty("data");
        Assert.Equal(a, pinned.String("instanceId"));
        Assert.False(pinned.GetProperty("isActiveTab").GetBoolean());
        Assert.All(calls, request => Assert.Equal("status", request.Operation));
        Assert.Equal(0, legacy.Device.SendCount);
    }
}

using System.Diagnostics;
using SerialMonitor.Tools;

namespace SerialMonitor.WinUI.Tests;

public sealed class Com0ComTestLeaseTests(Com0ComSuiteFixture suite)
{
    private static string UniqueName() => Com0ComTestLease.SuiteName + ".test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void EveryOptInTriggersTheAssemblyFixture()
    {
        Assert.Equal(Com0ComSuiteFixture.NeedsPorts(Environment.GetEnvironmentVariable), suite.HasLease);
        Assert.False(Com0ComSuiteFixture.NeedsPorts(_ => null));
        Assert.False(Com0ComSuiteFixture.NeedsPorts(_ => "0"));
        foreach (var variable in new[]
        {
            "SERIAL_MONITOR_TEST_COM0COM_PAIR0", "SERIAL_MONITOR_TEST_COM0COM_PAIR1",
            "SERIAL_COM0COM_ROUTING_TEST", "SERIAL_COM0COM_TEST",
            "SERIAL_COM0COM_STRESS_TEST", "SERIAL_COM0COM_SOAK_TEST"
        })
            Assert.True(Com0ComSuiteFixture.NeedsPorts(key => key == variable ? "1" : null), variable);
    }

    [Fact]
    public async Task WaitingSessionAcquiresOnlyAfterRelease()
    {
        var token = TestContext.Current.CancellationToken;
        var name = UniqueName();
        var messages = new List<string>();
        using var owner = await Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token);
        var next = Com0ComTestLease.AcquireAsync(name, TimeSpan.FromSeconds(5), token, messages.Add);
        Assert.False(next.IsCompleted);
        owner.Dispose();
        using var successor = await next;
        Assert.Collection(messages,
            message => Assert.Contains("Waiting", message),
            message => Assert.Contains("acquired", message));
        await Assert.ThrowsAsync<TimeoutException>(() => Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token));
    }

    [Fact]
    public async Task CancellationAndTimeoutCannotStealOrReleaseTheOwner()
    {
        var name = UniqueName();
        var token = TestContext.Current.CancellationToken;
        using var first = await Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = Com0ComTestLease.AcquireAsync(name, TimeSpan.FromSeconds(10), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Com0ComTestLease.AcquireAsync(name, TimeSpan.FromMilliseconds(10), token));
        first.Dispose();
        using var next = await Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token);
    }

    [Fact]
    public async Task BenchmarkChildJoinsWithoutDeadlockAndProtectsThePairIfParentExitsFirst()
    {
        var name = UniqueName();
        var token = TestContext.Current.CancellationToken;
        using var owner = await Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token);
        var child = new ProcessStartInfo();
        owner.InviteReceiver(child);
        var ticket = child.Environment["SERIAL_MONITOR_BENCHMARK_RECEIVER"];
        Assert.Throws<InvalidOperationException>(() => Com0ComTestLease.JoinReceiver(name, null));
        Assert.Throws<WaitHandleCannotBeOpenedException>(() =>
            Com0ComTestLease.JoinReceiver(name, Guid.NewGuid().ToString("N")));
        using var receiver = Com0ComTestLease.JoinReceiver(name, ticket);
        owner.Dispose();
        await Assert.ThrowsAsync<TimeoutException>(() => Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token));
        receiver.Dispose();
        using var fresh = await Com0ComTestLease.AcquireAsync(name, TimeSpan.Zero, token);
        Assert.Throws<WaitHandleCannotBeOpenedException>(() => Com0ComTestLease.JoinReceiver(name, ticket));
    }
}

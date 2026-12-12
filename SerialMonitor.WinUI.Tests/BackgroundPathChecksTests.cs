using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class BackgroundPathChecksTests
{
    [Fact]
    public async Task UnresponsiveLocationsDoNotQueueUnlimitedWorkers()
    {
        var checks = new BackgroundPathChecks();
        using var stop = new CancellationTokenSource();
        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        var slow = Enumerable.Range(0, 2).Select(_ => checks.RunAsync(() =>
        {
            entered.Signal();
            return release.Wait(TimeSpan.FromSeconds(10));
        }, stop.Token)).ToArray();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            stop.Cancel();
            foreach (var task in slow) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            var next = checks.RunAsync(() => true, default);
            Assert.False(next.IsCompleted);
            release.Set();
            Assert.True(await next);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task NewPathWinsOverDiscoveryAndPendingChecks()
    {
        var guide = new PluginGuideViewModel();
        guide.ToolPath = Path.Combine(Path.GetTempPath(), "missing.exe");
        guide.RefreshToolPath();
        guide.ToolPath = "invalid";
        var validation = guide.PathStatus;
        await Task.Delay(400);
        Assert.Equal("invalid", guide.ToolPath);
        Assert.Equal(validation, guide.PathStatus);
        Assert.Contains("절대 경로", validation);
    }
}

namespace SerialMonitor.WinUI.Tests;

public sealed class SshTerminalStartupTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task FailedInitializationAndMissingReadyRequireANewRenderer()
    {
        var failed = new SshTerminalStartup();
        await Assert.ThrowsAsync<IOException>(() => failed.InitializeAsync(
            () => Task.FromException(new IOException("WebView2")), Limit));
        Assert.False(failed.CanReuse);

        var stalled = new SshTerminalStartup();
        await Assert.ThrowsAsync<TimeoutException>(() => stalled.InitializeAsync(() => Task.CompletedTask, TimeSpan.Zero));
        Assert.False(stalled.CanReuse);
        stalled.Retire();

        var replacement = new SshTerminalStartup();
        var retry = replacement.InitializeAsync(() => Task.CompletedTask, Limit);
        failed.SignalReady();
        stalled.SignalReady();
        Assert.False(retry.IsCompleted);
        replacement.SignalReady();
        await retry;
        Assert.True(replacement.Ready);
    }

    [Fact]
    public async Task ProcessLossInvalidatesEvenASuccessfullyInitializedRenderer()
    {
        var startup = new SshTerminalStartup();
        var first = startup.InitializeAsync(() => Task.CompletedTask, Limit);
        Assert.Same(first, startup.InitializeAsync(() => throw new InvalidOperationException(), Limit));
        startup.SignalReady();
        await first;
        Assert.True(startup.Ready);
        startup.Retire();
        Assert.False(startup.Ready);
        Assert.False(startup.CanReuse);
    }

    [Fact]
    public async Task RetiringDuringNavigationReleasesPendingWaiters()
    {
        var startup = new SshTerminalStartup();
        var pending = startup.InitializeAsync(() => Task.CompletedTask, Limit);
        startup.Retire();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(startup.CanReuse);
    }
}

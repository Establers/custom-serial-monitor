using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed class SecondaryLoginTests
{
    [Fact]
    public async Task SerializesLoginsAndWaitsForAnInterruptedHandshakeBeforeDisposingAuthentication()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var logins = new SecondaryLogins();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = logins.ConnectAsync(async token =>
        {
            using var callback = token.Register(() => cancelled.TrySetResult());
            await release.Task.WaitAsync(timeout.Token);
            token.ThrowIfCancellationRequested();
            return true;
        }, timeout.Token);
        var started = false;
        Task<bool> Next() => logins.ConnectAsync(_ => Task.FromResult(started = true), timeout.Token);
        var waiting = Next();
        Assert.False(started);
        logins.Stop();
        var drained = logins.DrainAsync();
        await cancelled.Task.WaitAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Next);
        Assert.False(drained.IsCompleted);
        release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await drained.WaitAsync(timeout.Token);
        Assert.False(started);
    }

    [Fact]
    public async Task FailedLoginDoesNotPoisonSubsequentTransfers()
    {
        var logins = new SecondaryLogins();
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<IOException>(() =>
            logins.ConnectAsync<bool>(_ => throw new IOException("failed"), token));
        Assert.True(await logins.ConnectAsync(_ => Task.FromResult(true), token));
        await logins.DrainAsync();
    }
}

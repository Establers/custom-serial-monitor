namespace SerialMonitor.Ssh;

public sealed partial class SshSession
{
    // SSH.NET can wait synchronously during authentication even after the
    // caller cancels. It still owns the client and authentication objects
    // until that call returns. Never pass a late connection to a new tab.
    private static readonly SemaphoreSlim RetiringLogins = new(8, 8);

    private static async Task<AuthenticatedConnection> ConnectTerminalAsync(SshProfile profile, string secret,
        SshProfileStore store, Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm,
        CancellationToken token, string? reconnectPin)
    {
        var pending = Task.Run(() => AuthenticateAsync(profile, secret, store, confirm, token, reconnectPin), token);
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Bound outstanding cleanups under repeated cancel/retry. If all
            // slots are busy, this attempt keeps ownership until it drains.
            if (pending.IsCanceled) throw;
            var slot = RetiringLogins.Wait(0);
            // A completed login may need synchronous socket disposal. Even
            // if cancellation runs inline on the UI, cleanup stays off it.
            var cleanup = Task.Run(() => DiscardLoginAsync(pending, slot));
            if (!slot) await cleanup.ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DiscardLoginAsync(Task<AuthenticatedConnection> pending, bool release)
    {
        try
        {
            using var unused = await pending.ConfigureAwait(false);
        }
        catch (Exception) { /* Cancellation already won. Observe the abandoned login's result. */ }
        finally { if (release) RetiringLogins.Release(); }
    }
}

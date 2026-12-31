namespace SerialMonitor.Ssh;

// SSH.NET's authentication method (and possibly its private key) belongs to the
// interactive connection. Only the handshakes borrow it, never the data streams.
internal sealed class SecondaryLogins
{
    private readonly SemaphoreSlim _login = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _cancel;

    internal async Task<T> ConnectAsync<T>(Func<CancellationToken, Task<T>> connect, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        await _login.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            lifetime.Token.ThrowIfCancellationRequested();
            return await connect(lifetime.Token).ConfigureAwait(false);
        }
        finally { _login.Release(); }
    }

    // Shell closing can run on a protocol callback. Do not wait there for a
    // stalled login or for cancellation callbacks doing network cleanup.
    internal void Stop()
    {
        lock (_gate) _cancel ??= _stop.CancelAsync();
    }

    internal async Task DrainAsync()
    {
        Stop();
        try { await _cancel!.ConfigureAwait(false); }
        finally
        {
            await _login.WaitAsync().ConfigureAwait(false);
            _login.Release();
        }
    }
}

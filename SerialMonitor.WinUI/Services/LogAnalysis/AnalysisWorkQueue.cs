namespace SerialMonitor.WinUI.Services.LogAnalysis;

// One foreground scan per window. If a device driver stalls inside an OS
// call, a closed tab may hand off the slot once without disposing live state.
internal sealed class AnalysisWorkQueue
{
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly Lock _gate = new();
    private Lease? _draining, _pending;

    internal async Task<Lease> EnterAsync(CancellationToken token)
    {
        await _slot.WaitAsync(token).ConfigureAwait(false);
        return new(this);
    }

    internal sealed class Lease(AnalysisWorkQueue owner) : IDisposable
    {
        private bool _released;

        internal void Detach()
        {
            lock (owner._gate)
            {
                if (_released || owner._draining == this) return;
                if (owner._draining != null)
                {
                    // This is the only other holder of the foreground slot.
                    // Transfer it as soon as the first stalled call finishes.
                    owner._pending = this;
                    return;
                }
                owner._draining = this;
                owner._slot.Release();
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_released) return;
                _released = true;
                if (owner._draining == this)
                {
                    owner._draining = owner._pending;
                    if (owner._pending == null) return;
                }
                owner._pending = null;
                owner._slot.Release();
            }
        }
    }

    internal static async Task CloseAsync(Task operation, Action release, Func<Lease?> active,
        Action<Exception> report, TimeSpan timeout)
    {
        // Keep ownership in this continuation even after the window stops waiting.
        async Task RetireAsync()
        {
            try { await operation.ConfigureAwait(false); }
            catch (Exception ex) { report(ex); }
            try { await Task.Run(release).ConfigureAwait(false); }
            catch (Exception ex) { report(ex); }
        }

        var retirement = RetireAsync();
        try { await retirement.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { active()?.Detach(); }
    }
}

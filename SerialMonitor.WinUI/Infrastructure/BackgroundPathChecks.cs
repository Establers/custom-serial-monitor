namespace SerialMonitor.WinUI.Infrastructure;

// Windows may keep a synchronous network path lookup blocked past cancellation.
// Keep the slot until the actual lookup exits, even after its UI caller leaves.
internal sealed class BackgroundPathChecks
{
    private readonly SemaphoreSlim _slots = new(2, 2);

    internal async Task<T> RunAsync<T>(Func<T> lookup, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await _slots.WaitAsync(deadline.Token).ConfigureAwait(false);
            var worker = Task.Run(() =>
            {
                try { return lookup(); }
                finally { _slots.Release(); }
            });
            try { return await worker.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                _ = worker.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("File location check timed out.");
        }
    }
}

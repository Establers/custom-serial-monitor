namespace SerialMonitor.WinUI.Infrastructure;

// A single owner schedules at most one formatting operation ahead. The
// enumerator fills the caller's pooled buffer, never a WebView mapping.
internal sealed class XtermRestoreReader(IEnumerable<int> chunks, CancellationToken token) : IAsyncDisposable
{
    private readonly IEnumerator<int> _chunks = chunks.GetEnumerator();
    private Task<int?>? _pending;

    public void Prepare() => _pending ??= Task.Run<int?>(() =>
        _chunks.MoveNext() ? _chunks.Current : null, token);

    public async ValueTask<int?> ReadAsync()
    {
        Prepare();
        try { return await _pending!.ConfigureAwait(false); }
        finally { _pending = null; }
    }

    public async ValueTask DisposeAsync()
    {
        // Even a canceled or rejected browser write cannot release the
        // buffer while a formatter is still filling it.
        try
        {
            if (_pending is not null) await _pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _chunks.Dispose(); }
    }
}

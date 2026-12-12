namespace SerialMonitor.WinUI.Infrastructure;

// A filesystem call may outlive cancellation or a timeout on a network drive.
// Keep that worker until it returns, including when the user retries.
internal sealed class LogFileProbe(Func<string, bool>? exists = null, TimeSpan? timeout = null)
{
    private readonly Func<string, bool> _exists = exists ?? File.Exists;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private Task<bool>? _active;

    internal async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<bool> probe;
        lock (_gate)
        {
            if (_active is { IsCompleted: false })
                throw new InvalidOperationException("The previous log file check is still running.");
            probe = _active = Task.Run(() => _exists(path), cancellationToken);
        }
        try { return await probe.WaitAsync(_timeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("Log file check timed out. Check the drive or network folder.", ex);
        }
    }
}

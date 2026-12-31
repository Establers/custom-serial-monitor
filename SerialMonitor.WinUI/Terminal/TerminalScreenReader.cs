using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI;

// Cancel the caller's wait independently of the browser. ExecuteScriptAsync can
// remain outstanding after cancellation, so the actual call owns the one slot.
internal sealed class TerminalScreenReader
{
    private readonly object _gate = new();
    private Task<string>? _pending;

    internal Task<string> ReadAsync(Func<Task<string>> start, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_pending is { IsCompleted: false })
                throw new AutomationException("busy", "The terminal is still processing the previous screen read.");
            var pending = _pending = start();
            _ = pending.ContinueWith(t =>
            {
                _ = t.Exception;
                lock (_gate)
                    if (ReferenceEquals(t, _pending)) _pending = null;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return pending.WaitAsync(TimeSpan.FromSeconds(3), token);
        }
    }
}

using System.Collections.Concurrent;

namespace SerialMonitor.WinUI.Tests;

// Drive asynchronous completions on one caller thread, as the WinUI
// dispatcher does, while deterministically injecting live UI operations.
internal sealed class FilterUiContext : SynchronizationContext, IDisposable
{
    private readonly SynchronizationContext? _previous = Current;
    private readonly BlockingCollection<Action> _queue = new();

    public FilterUiContext() => SetSynchronizationContext(this);
    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add(() => callback(state));

    public bool Complete(Task<bool> task)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!task.IsCompleted)
        {
            if (_queue.TryTake(out var action, 100, timeout.Token)) action();
        }
        return task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SetSynchronizationContext(_previous);
        _queue.Dispose();
    }
}

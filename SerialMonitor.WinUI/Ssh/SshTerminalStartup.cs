namespace SerialMonitor.WinUI;

// One startup per WebView. A late ready message must never revive a failed
// renderer or complete the next renderer's startup.
internal sealed class SshTerminalStartup
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _load;
    private bool _retired;

    internal bool CanReuse => !_retired && _load is not { IsFaulted: true } and not { IsCanceled: true };
    internal bool Ready => CanReuse && _load?.IsCompletedSuccessfully == true;

    internal Task InitializeAsync(Func<Task> initialize, TimeSpan timeout)
    {
        if (!CanReuse) throw new InvalidOperationException("WebView2 is no longer available.");
        return _load ??= LoadAsync(initialize).WaitAsync(timeout);
    }

    private async Task LoadAsync(Func<Task> initialize)
    {
        await initialize();
        await _ready.Task;
    }

    internal void SignalReady() => _ready.TrySetResult();

    internal void Retire()
    {
        _retired = true;
        _ready.TrySetCanceled();
    }
}

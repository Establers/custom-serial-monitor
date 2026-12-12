using System.Diagnostics;

namespace SerialMonitor.Core.Sequences;

// One sequential runner owns this control. A send cannot be suspended halfway
// through a write. Timed waits, including the final delay, can pause immediately.
public sealed class SequenceExecutionControl
{
    private readonly object _gate = new();
    private TaskCompletionSource _changed = NewSignal();
    private bool _pauseRequested, _isPaused;
    private long? _deadline;
    private long _remaining;
    private Action<long>? _updateDeadline;

    public event Action? StateChanged;
    // The recording gate must change before manual input or the runner can proceed.
    internal event Action<bool>? RecordingPauseChanged;

    public bool IsPauseRequested { get { lock (_gate) return _pauseRequested; } }
    public bool IsPaused { get { lock (_gate) return _isPaused; } }
    public TimeSpan? Remaining
    {
        get
        {
            lock (_gate)
                return _deadline is long end
                    ? Stopwatch.GetElapsedTime(0, _isPaused ? _remaining : Math.Max(0, end - Stopwatch.GetTimestamp()))
                    : null;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_pauseRequested) return;
            _pauseRequested = true;
            if (_deadline.HasValue) EnterPause();
        }
        StateChanged?.Invoke();
    }

    private void EnterPause()
    {
        if (_deadline is long end) _remaining = Math.Max(0, end - Stopwatch.GetTimestamp());
        _isPaused = true;
        RecordingPauseChanged?.Invoke(true);
        Pulse();
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_pauseRequested) return;
            if (_isPaused)
            {
                if (_deadline.HasValue)
                {
                    _deadline = Stopwatch.GetTimestamp() + _remaining;
                    _updateDeadline?.Invoke(_deadline.Value);
                }
                RecordingPauseChanged?.Invoke(false);
            }
            _pauseRequested = _isPaused = false;
            Pulse();
        }
        StateChanged?.Invoke();
    }

    public async Task<bool> WaitWhilePausedAsync(CancellationToken token)
    {
        var waited = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task wait;
            bool notify;
            lock (_gate)
            {
                if (!_pauseRequested) return waited;
                notify = !_isPaused;
                if (notify) EnterPause();
                wait = _changed.Task;
            }
            if (notify) StateChanged?.Invoke();
            waited = true;
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public Task DelayAsync(int milliseconds, CancellationToken token) =>
        WaitUntilAsync(Stopwatch.GetTimestamp() + (long)(milliseconds * (double)Stopwatch.Frequency / 1000), token);

    internal async Task WaitUntilAsync(long deadline, CancellationToken token, Action<long>? updateDeadline = null)
    {
        lock (_gate)
        {
            _deadline = deadline;
            _updateDeadline = updateDeadline;
        }
        try
        {
            while (true)
            {
                await WaitWhilePausedAsync(token).ConfigureAwait(false);
                Task changed;
                long remaining;
                lock (_gate)
                {
                    if (_pauseRequested) continue;
                    remaining = _deadline.Value - Stopwatch.GetTimestamp();
                    if (remaining <= 0)
                    {
                        _deadline = null;
                        return;
                    }
                    changed = _changed.Task;
                }
                // Cancel the old timer on every pause, even for multi-hour waits.
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var timer = Task.Delay((int)Math.Ceiling(remaining * 1000d / Stopwatch.Frequency), stop.Token);
                await Task.WhenAny(timer, changed).ConfigureAwait(false);
                stop.Cancel();
            }
        }
        finally
        {
            lock (_gate)
            {
                _deadline = null;
                _updateDeadline = null;
            }
        }
    }

    public void EndRun()
    {
        lock (_gate)
        {
            _pauseRequested = _isPaused = false;
            Pulse();
        }
    }

    private void Pulse()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

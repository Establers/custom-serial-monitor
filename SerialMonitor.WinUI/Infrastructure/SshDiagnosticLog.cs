namespace SerialMonitor.WinUI.Infrastructure;

internal enum SshStage
{
    Connecting, ConfirmingHost, Connected, Retrying, Cancelled, ConnectFailed,
    SessionFailed, RendererUnresponsive, TerminalFailed, Ended
}

// Only fixed stage names, process-local tab numbers and counters. Do not retain
// a profile, exception message, terminal content, or a reference to a control.
internal sealed class SshDiagnosticLog(Action<string> publish)
{
    private readonly Lock _gate = new();
    private readonly Queue<string> _recent = new();
    private readonly HashSet<Tab> _active = [];
    private int _nextId;

    internal Tab CreateTab() => new(this, Interlocked.Increment(ref _nextId));

    internal sealed class Tab(SshDiagnosticLog log, int id)
    {
        private long _attempt, _queued, _posted, _rendered, _inputQueued, _inputRejected;
        private SshStage _stage;
        private string? _lastSnapshot;

        internal void Input(bool queued)
        {
            if (queued) Interlocked.Increment(ref _inputQueued);
            else Interlocked.Increment(ref _inputRejected);
        }

        internal void Queued() => Interlocked.Increment(ref _queued);
        internal void Posted() => Interlocked.Increment(ref _posted);
        internal void Rendered() => Interlocked.Increment(ref _rendered);
        private string Counts => $"tab={id} attempt={_attempt} queued={Interlocked.Read(ref _queued)} " +
            $"posted={Interlocked.Read(ref _posted)} rendered={Interlocked.Read(ref _rendered)} " +
            $"inputQueued={Interlocked.Read(ref _inputQueued)} inputRejected={Interlocked.Read(ref _inputRejected)}";

        // Called under the log lock. Unchanged minute samples must not evict the
        // connection history that led to this stall.
        internal string? ChangedSnapshot(long probe)
        {
            var snapshot = $"{Counts} stage={_stage} probe={probe}";
            if (snapshot == _lastSnapshot) return null;
            return _lastSnapshot = snapshot;
        }

        internal void Record(SshStage stage, Exception? error = null)
        {
            lock (log._gate)
            {
                _stage = stage;
                if (stage is SshStage.Connecting or SshStage.Retrying) _attempt++;
                if (stage == SshStage.Connecting) log._active.Add(this);
                if (stage == SshStage.Ended) log._active.Remove(this);
                var detail = error is null ? "" : $" {error.GetType().Name} 0x{error.HResult:X8}";
                log.Append($"{Counts} {stage}{detail}");
                log.Publish();
            }
        }
    }

    internal void CaptureStall(long delayMs, long probe)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var tab in _active)
            {
                if (tab.ChangedSnapshot(probe) is not { } snapshot) continue;
                Append($"{snapshot} pendingMs={delayMs}");
                changed = true;
            }
            if (changed) Publish();
        }
    }

    private void Append(string entry)
    {
        if (_recent.Count == 32) _recent.Dequeue();
        _recent.Enqueue($"{DateTimeOffset.UtcNow:O} {entry}");
    }

    private void Publish() => publish(string.Join(Environment.NewLine, _recent));
}

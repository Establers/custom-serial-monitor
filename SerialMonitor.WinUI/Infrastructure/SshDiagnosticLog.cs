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
        private long _queued, _posted, _rendered;
        internal void Queued() => Interlocked.Increment(ref _queued);
        internal void Posted() => Interlocked.Increment(ref _posted);
        internal void Rendered() => Interlocked.Increment(ref _rendered);
        internal string Counts => $"tab={id} queued={Interlocked.Read(ref _queued)} " +
            $"posted={Interlocked.Read(ref _posted)} rendered={Interlocked.Read(ref _rendered)}";

        internal void Record(SshStage stage, Exception? error = null)
        {
            lock (log._gate)
            {
                if (stage == SshStage.Connecting) log._active.Add(this);
                if (stage == SshStage.Ended) log._active.Remove(this);
                var detail = error is null ? "" : $" {error.GetType().Name} 0x{error.HResult:X8}";
                log.Append($"{Counts} {stage}{detail}");
                log.Publish();
            }
        }
    }

    internal void CaptureStall(long delayMs)
    {
        lock (_gate)
        {
            if (_active.Count == 0) return;
            foreach (var tab in _active) Append($"{tab.Counts} pendingMs={delayMs}");
            Publish();
        }
    }

    private void Append(string entry)
    {
        if (_recent.Count == 32) _recent.Dequeue();
        _recent.Enqueue($"{DateTimeOffset.UtcNow:O} {entry}");
    }

    private void Publish() => publish(string.Join(Environment.NewLine, _recent));
}

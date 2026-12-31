using SerialMonitor.Core.Automation;
using System.Diagnostics;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalSession
{
    private long _activity;
    private long _lastActivity;
    private int _pendingChunks;
    private AgentWrite? _agentWrite;

    internal (long Version, bool Idle) Activity
    {
        get
        {
            lock (_gate) return (_activity, Idle);
        }
    }

    private bool Idle => AcceptingInput && !_paused && _queuedChars == 0 && _lastResize is null &&
        _agentWrite is null && _pendingChunks == 0 &&
        Stopwatch.GetElapsedTime(_lastActivity) >= TimeSpan.FromMilliseconds(100);

    // ConPTY often emits cursor movement and the corresponding menu repaint in separate chunks.
    // Call under _gate. Even an unchanged line must invalidate input based on an earlier frame.
    private void Changed()
    {
        _activity++;
        _lastActivity = Stopwatch.GetTimestamp();
    }

    internal void ViewChanged()
    {
        lock (_gate) Changed();
    }

    private sealed record AgentWrite(long Version, Func<bool> Allowed, CancellationToken Token, Func<bool>? PermissionCurrent)
    {
        internal readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Task<bool> SendAgentAsync(string text, long version, Func<bool> allowed, CancellationToken token,
        Func<bool>? permissionCurrent = null)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!Idle || _activity != version || !allowed()) return Task.FromResult(false);
            var pending = new AgentWrite(version, allowed, token, permissionCurrent);
            if (!_input.Writer.TryWrite(new Input(text) { Agent = pending })) return Task.FromResult(false);
            _agentWrite = pending;
            return pending.Result.Task.WaitAsync(token);
        }
    }

    private void WriteAgent(Stream stream, AgentWrite pending, byte[] bytes)
    {
        // Commit at the writer, not at enqueue. A manual edit, new output or permission
        // change wins until this point. Never hold the session lock across native I/O.
        var current = pending.PermissionCurrent?.Invoke() ?? true;
        lock (_gate)
        {
            if (!current || _agentWrite != pending || _activity != pending.Version || !AcceptingInput ||
                pending.Token.IsCancellationRequested || !pending.Allowed())
            {
                _agentWrite = null;
                pending.Result.TrySetResult(false);
                return;
            }
            Changed();
        }
        try
        {
            stream.Write(bytes);
            lock (_gate) { _agentWrite = null; Changed(); }
            pending.Result.TrySetResult(true);
        }
        catch
        {
            pending.Result.TrySetException(new AutomationException("input_uncertain",
                "Terminal write failed. Delivery is unknown. Do not replay input."));
            throw;
        }
    }

    private void EndAgentWrite()
    {
        lock (_gate)
        {
            _agentWrite?.Result.TrySetCanceled();
            _agentWrite = null;
        }
    }
}

using System.Text;
using System.Threading.Channels;

namespace SerialMonitor.WinUI;

// A session is single-use. Only the input worker writes to or resizes the console.
internal sealed partial class LocalTerminalSession : ITerminalSession
{
    private const int PasteBudget = 1024 * 1024 + 12; // Include bracketed-paste markers.
    private const int KeyReserve = 65536;
    private const int ChunkSize = 16 * 1024;
    private static readonly TimeSpan FinalFrameLimit = TimeSpan.FromSeconds(5);
    private const int MaxPendingInputs = 256;
    // Reserve a slot for the last viewport. Lost resizes otherwise leave a full-screen
    // program permanently painting against an obsolete console size.
    private readonly Channel<Input> _input = Channel.CreateBounded<Input>(MaxPendingInputs + 1);
    private readonly object _gate = new();
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstOutput = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Input? _lastResize;
    private int _queuedChars;
    private volatile bool _paused;
    private int _running;
    private volatile bool _stopped;
    private CancellationToken _lifetime;

    private sealed class Input(string? text)
    {
        public string? Text { get; } = text;
        public AgentWrite? Agent { get; init; }
        public (int Columns, int Rows) Size { get; set; }
    }

    internal Task<int> Started => _started.Task;
    public bool AcceptingInput => Started.IsCompletedSuccessfully && !_stopped && !_lifetime.IsCancellationRequested;
    internal bool InputPaused => _paused;
    public bool TrySend(string data) => Enqueue(data, paste: false, reply: false);
    public bool TryPaste(string data) => Enqueue(data, paste: true, reply: false);
    internal bool TryReply(string data) => Enqueue(data, paste: false, reply: true);

    private bool Enqueue(string data, bool paste, bool reply)
    {
        lock (_gate)
        {
            if (!AcceptingInput || _paused && !reply || paste && data.Length > PasteBudget) return false;
            var limit = paste ? PasteBudget : PasteBudget + KeyReserve;
            if (_input.Reader.Count >= MaxPendingInputs || data.Length > limit - _queuedChars || !paste && data.Length > KeyReserve ||
                !_input.Writer.TryWrite(new(data)))
            {
                // Do not deliver a later Enter after losing part of an edit. Keep output
                // and the child alive while the user inspects the line before resuming.
                if (!reply) _paused = true;
                Changed();
                return false;
            }
            _queuedChars += data.Length;
            Changed();
            _lastResize = null;
            return true;
        }
    }

    internal bool ResumeInput()
    {
        lock (_gate)
        {
            if (!AcceptingInput || _queuedChars != 0 || _agentWrite is not null) return false;
            _paused = false;
            Changed();
            return true;
        }
    }

    public bool Resize(int columns, int rows)
    {
        lock (_gate)
        {
            if (!AcceptingInput) return false;
            if (_lastResize is null)
            {
                var request = new Input(null);
                if (!_input.Writer.TryWrite(request)) return false;
                _lastResize = request;
            }
            _lastResize.Size = (columns, rows);
            Changed();
            return true;
        }
    }

    internal Task<int> RunAsync(LocalProfile profile, int columns, int rows,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("This terminal session has already been started.");
        _lifetime = token;
        return Task.Run(async () =>
        {
            try
            {
                using var pty = WindowsPseudoConsole.Open(profile, columns, rows, token);
                lock (_gate) Changed();
                _started.SetResult(pty.ProcessId);
                return await PumpAsync(pty, render, token).ConfigureAwait(false);
            }
            finally
            {
                _stopped = true;
                EndAgentWrite();
                _started.TrySetCanceled();
            }
        });
    }

    private async Task<int> PumpAsync(WindowsPseudoConsole pty,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        var opened = System.Diagnostics.Stopwatch.GetTimestamp();
        using var outputLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var inputLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var output = Channel.CreateBounded<byte[]>(8);
        var reader = Task.Factory.StartNew(() => Read(pty.Output, output.Writer, outputLifetime.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var renderer = RenderAndReleaseAsync();
        // Synchronous pipe writes can stall behind a busy shell. Keep them off the shared
        // pool that must still run session cancellation and drain other tabs.
        var writer = Task.Factory.StartNew(() => Write(pty, inputLifetime.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var exit = pty.WaitForExitAsync();
        try
        {
            var first = await Task.WhenAny(exit, renderer, writer).WaitAsync(token).ConfigureAwait(false);
            await first.ConfigureAwait(false);
        }
        finally
        {
            _stopped = true;
            inputLifetime.Cancel();
            _input.Writer.TryComplete();
            // CreateProcess can return before the client attaches to the pseudoconsole.
            // Closing in that gap may strand the client in a Windows startup error dialog.
            // Keep draining the pipe during this bounded grace period for silent shells.
            if (!_firstOutput.Task.IsCompleted && !exit.IsCompleted)
                await Task.WhenAny(_firstOutput.Task, exit, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            // A VT initialization sequence can originate from conhost itself before
            // cmd.exe attaches. Do not treat that first write as a ready prompt.
            var grace = TimeSpan.FromMilliseconds(250) - System.Diagnostics.Stopwatch.GetElapsedTime(opened);
            if (grace > TimeSpan.Zero && !exit.IsCompleted)
                await Task.WhenAny(exit, Task.Delay(grace)).ConfigureAwait(false);
            // Start the deadline before Close: older Windows builds wait for the last frame.
            // The reader keeps draining native bytes even after delivery to WebView2 stops.
            outputLifetime.CancelAfter(FinalFrameLimit);
            // A cancellation can originate on the XAML thread. Never run the blocking
            // native close inline on that thread, including during application shutdown.
            var close = Task.Run(pty.Close);
            if (token.IsCancellationRequested && !exit.IsCompleted)
            {
                await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                // An early close can leave a client waiting in Windows initialization.
                // Only on session cancellation, use the original owned process handle.
                if (!exit.IsCompleted) pty.StopUnresponsiveClient();
            }
            await close.ConfigureAwait(false);
            try { await Task.WhenAll(reader, writer, renderer, exit).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && renderer.IsCanceled)
            {
                throw new TimeoutException("Terminal renderer did not finish the last frame.");
            }
        }
        token.ThrowIfCancellationRequested();
        return await exit.ConfigureAwait(false);

        async Task RenderAndReleaseAsync()
        {
            try { await RenderAsync(output.Reader, render, outputLifetime.Token).ConfigureAwait(false); }
            // Even when the renderer fails after shell exit, release the drain worker.
            finally { outputLifetime.Cancel(); }
        }
    }

    private void Read(Stream stream, ChannelWriter<byte[]> output, CancellationToken token)
    {
        var buffer = new byte[ChunkSize];
        try
        {
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                _firstOutput.TrySetResult();
                // Even on cancellation keep draining until ClosePseudoConsole breaks the pipe.
                if (token.IsCancellationRequested) continue;
                lock (_gate) { Changed(); _pendingChunks++; }
                try { output.WriteAsync(buffer[..count], token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
            output.TryComplete();
        }
        catch (Exception ex)
        {
            output.TryComplete(ex);
            stream.Dispose();
        }
    }

    private async Task RenderAsync(ChannelReader<byte[]> output,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        var batch = new byte[4 * ChunkSize];
        while (await output.WaitToReadAsync(token).ConfigureAwait(false))
        {
            var used = 0;
            var chunks = 0;
            while (used <= batch.Length - ChunkSize && output.TryRead(out var chunk))
            {
                chunk.CopyTo(batch, used);
                used += chunk.Length;
                chunks++;
            }
            if (used > 0) await render(batch.AsMemory(0, used), token).WaitAsync(token).ConfigureAwait(false);
            lock (_gate) { _pendingChunks -= chunks; Changed(); }
        }
    }

    private void Write(WindowsPseudoConsole pty, CancellationToken token)
    {
        try
        {
            while (_input.Reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
            {
                token.ThrowIfCancellationRequested();
                if (!_input.Reader.TryRead(out var request)) continue;
                if (request.Text is { } text)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    if (request.Agent is { } pending)
                    {
                        WriteAgent(pty.Input, pending, bytes);
                        continue;
                    }
                    for (var offset = 0; offset < bytes.Length; offset += ChunkSize)
                    {
                        token.ThrowIfCancellationRequested();
                        pty.Input.Write(bytes, offset, Math.Min(ChunkSize, bytes.Length - offset));
                    }
                    lock (_gate) { _queuedChars -= text.Length; Changed(); }
                }
                else
                {
                    (int Columns, int Rows) size;
                    lock (_gate)
                    {
                        if (request == _lastResize) _lastResize = null;
                        size = request.Size;
                    }
                    pty.Resize(size.Columns, size.Rows);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }
}

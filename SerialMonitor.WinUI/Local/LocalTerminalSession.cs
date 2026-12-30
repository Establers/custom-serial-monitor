using System.Text;
using System.Threading.Channels;

namespace SerialMonitor.WinUI;

// A session is single-use. Only the input worker writes to or resizes the console.
internal sealed class LocalTerminalSession : ITerminalSession
{
    private const int MaxQueuedChars = 1024 * 1024 + 12; // One large paste plus bracketed-paste markers.
    private const int ChunkSize = 16 * 1024;
    private readonly Channel<Input> _input = Channel.CreateBounded<Input>(256);
    private readonly object _gate = new();
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Input? _lastResize;
    private int _queuedChars;
    private volatile bool _stopped;

    private sealed class Input(string? text)
    {
        public string? Text { get; } = text;
        public (int Columns, int Rows) Size { get; set; }
    }

    internal Task<int> Started => _started.Task;
    public bool AcceptingInput => !_stopped && Started.IsCompletedSuccessfully;
    public bool TrySend(string data) => data.Length <= 65536 && TryPaste(data);
    public bool TryPaste(string data)
    {
        lock (_gate)
        {
            if (!AcceptingInput || data.Length > MaxQueuedChars - _queuedChars ||
                !_input.Writer.TryWrite(new(data))) return false;
            _queuedChars += data.Length;
            _lastResize = null;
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
            return true;
        }
    }

    internal Task<int> RunAsync(LocalProfile profile, int columns, int rows,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token) =>
        Task.Run(async () =>
        {
            try
            {
                using var pty = WindowsPseudoConsole.Open(profile, columns, rows, token);
                _started.SetResult(pty.ProcessId);
                return await PumpAsync(pty, render, token).ConfigureAwait(false);
            }
            finally
            {
                _stopped = true;
                _started.TrySetCanceled();
            }
        });

    private async Task<int> PumpAsync(WindowsPseudoConsole pty,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        using var outputLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var inputLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var output = Channel.CreateBounded<byte[]>(8);
        var reader = Task.Factory.StartNew(() => Read(pty.Output, output.Writer, outputLifetime.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var renderer = RenderAndReleaseAsync();
        var writer = Task.Run(() => WriteAsync(pty, inputLifetime.Token));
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
            pty.Close();
            await Task.WhenAll(reader, writer, renderer, exit).ConfigureAwait(false);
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

    private static void Read(Stream stream, ChannelWriter<byte[]> output, CancellationToken token)
    {
        var buffer = new byte[ChunkSize];
        try
        {
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                // Even on cancellation keep draining until ClosePseudoConsole breaks the pipe.
                if (token.IsCancellationRequested) continue;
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

    private static async Task RenderAsync(ChannelReader<byte[]> output,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        var batch = new byte[4 * ChunkSize];
        while (await output.WaitToReadAsync(token).ConfigureAwait(false))
        {
            var used = 0;
            while (used <= batch.Length - ChunkSize && output.TryRead(out var chunk))
            {
                chunk.CopyTo(batch, used);
                used += chunk.Length;
            }
            if (used > 0) await render(batch.AsMemory(0, used), token).WaitAsync(token).ConfigureAwait(false);
        }
    }

    private async Task WriteAsync(WindowsPseudoConsole pty, CancellationToken token)
    {
        try
        {
            await foreach (var request in _input.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (request.Text is { } text)
                {
                    pty.Input.Write(Encoding.UTF8.GetBytes(text));
                    lock (_gate) _queuedChars -= text.Length;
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

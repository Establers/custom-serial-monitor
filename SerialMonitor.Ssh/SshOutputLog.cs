using System.Threading.Channels;

namespace SerialMonitor.Ssh;

// One writer per recording. The receive worker reuses its buffer as soon as
// rendering finishes, so only owned copies may enter the queue.
public sealed class SshOutputLog : IAsyncDisposable
{
    private const int BlockSize = 32768;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _abort = new();

    public string FilePath { get; }
    public Task Completion { get; }

    internal SshOutputLog(string path, Stream output)
    {
        FilePath = path;
        Completion = WriteAsync(output);
    }

    public static Task<SshOutputLog> StartAsync(string directory, SshProfile profile, CancellationToken token) =>
        Task.Run(() =>
        {
            if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException(nameof(directory));
            var host = new string(profile.Host.Take(64)
                .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray());
            var name = $"ssh-{host}-{profile.Port}-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.log";
            var path = Path.Combine(Directory.CreateDirectory(directory).FullName, name);
            token.ThrowIfCancellationRequested();
            // Make even an idle prompt visible to a reader without waiting for
            // a full buffer. FileMode.CreateNew never truncates a previous log.
            return new SshOutputLog(path, new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, bufferSize: 1, FileOptions.Asynchronous));
        }, token);

    public bool TryWrite(ReadOnlyMemory<byte> bytes)
    {
        if (Completion.IsCompleted) return false;
        if (bytes.Length <= BlockSize && _queue.Writer.TryWrite(bytes.ToArray())) return true;
        // Never stall the PTY on a slow disk or resume after a gap.
        Complete(new IOException("SSH log buffer full. Check the save location."));
        return false;
    }

    private async Task WriteAsync(Stream output)
    {
        try
        {
            await using (output.ConfigureAwait(false))
            {
                await foreach (var block in _queue.Reader.ReadAllAsync(_abort.Token).ConfigureAwait(false))
                    await output.WriteAsync(block, _abort.Token).ConfigureAwait(false);
                await output.FlushAsync(_abort.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                _queue.Writer.TryComplete();
                _abort.Dispose();
            }
        }
    }

    private void Complete(Exception? error = null)
    {
        lock (_gate)
        {
            // Drain accepted output even when the SSH connection was cancelled.
            // A stalled destination must not hold up tab shutdown indefinitely.
            if (_queue.Writer.TryComplete(error)) _abort.CancelAfter(TimeSpan.FromSeconds(5));
        }
    }

    public void Stop() => Complete();

    public ValueTask DisposeAsync()
    {
        Stop();
        return new(Completion);
    }
}

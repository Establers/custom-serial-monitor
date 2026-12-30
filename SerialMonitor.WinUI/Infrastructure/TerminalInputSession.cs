using System.Text;
using System.Threading.Channels;

namespace SerialMonitor.WinUI.Infrastructure;

// One ordered, bounded stream of keystrokes. Stopping discards unsent input;
// a later terminal session must never inherit an old paste or keypress.
internal sealed class TerminalInputSession : IAsyncDisposable
{
    internal const int MaxInputCharacters = 16_384;
    private const int QueueCapacity = 32;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private sealed record InputItem(string? Text, byte[]? Bytes,
        Func<CancellationToken, Task>? Operation = null, Action<CancellationToken>? Cancel = null);
    private readonly Channel<InputItem> _input;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationToken _sessionToken;
    private readonly Func<string, byte[], CancellationToken, Task> _send;
    private readonly Action<string> _reportError;
    private readonly Task _worker;
    private readonly object _stopGate = new();
    private Task? _stopCallbacks;
    private int _inputLocked;

    internal TerminalInputSession(
        Func<string, byte[], CancellationToken, Task> send,
        Action<string> reportError)
    {
        _send = send;
        _reportError = reportError;
        _sessionToken = _cancellation.Token;
        _input = Channel.CreateBounded<InputItem>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _worker = Task.Run(ProcessAsync);
    }

    internal bool TryEnqueue(string text)
    {
        if (_sessionToken.IsCancellationRequested || Volatile.Read(ref _inputLocked) != 0 || text.Length == 0) return false;
        try
        {
            if (text.Length > MaxInputCharacters)
                throw new InvalidOperationException("Direct input stopped: paste exceeds 16,384 characters.");
            if (_input.Writer.TryWrite(new(text, Utf8.GetBytes(text)))) return true;
            throw new InvalidOperationException("Direct input stopped: transmit queue is full. Some input was not sent.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            if (TryStop()) _reportError(ex.Message);
            return false;
        }
    }

    internal void SetInputLocked(bool locked) => Volatile.Write(ref _inputLocked, locked ? 1 : 0);

    // Driver changes join the keystroke queue, not merely its downstream write
    // semaphore: otherwise a change can overtake the tail of an earlier paste.
    internal Task<T> RunOrderedAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = 0; // queued, started, canceled before start
        void Cancel(CancellationToken canceled)
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) completion.TrySetCanceled(canceled);
        }
        var registration = token.Register(() => Cancel(token));
        var sessionRegistration = _sessionToken.Register(() => Cancel(_sessionToken));
        async Task ExecuteAsync(CancellationToken sessionToken)
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, sessionToken);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                completion.TrySetResult(await operation(linked.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException ex) { completion.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        if (_sessionToken.IsCancellationRequested || !_input.Writer.TryWrite(new(null, null, ExecuteAsync, Cancel)))
            completion.TrySetException(new InvalidOperationException("Driver change was not queued: direct input is stopped or its queue is full."));
        return ObserveAsync();

        async Task<T> ObserveAsync()
        {
            using (registration)
            using (sessionRegistration) return await completion.Task.ConfigureAwait(false);
        }
    }

    internal void Stop() => TryStop();

    private bool TryStop()
    {
        lock (_stopGate)
        {
            if (_stopCallbacks is not null) return false;
            // Publish cancellation synchronously, including to the Win32 FIFO.
            // The RX thread must never run a blocked driver's callbacks.
            _stopCallbacks = _cancellation.CancelAsync();
            _input.Writer.TryComplete();
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { await Task.WhenAll(_worker, _stopCallbacks!).ConfigureAwait(false); }
        finally { _cancellation.Dispose(); }
    }

    private async Task ProcessAsync()
    {
        var token = _sessionToken;
        try
        {
            await foreach (var item in _input.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (item.Operation is { } operation) await operation(token).ConfigureAwait(false);
                else
                {
                    token.ThrowIfCancellationRequested();
                    await _send(item.Text!, item.Bytes!, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (TryStop()) _reportError($"Direct input stopped: {ex.Message}");
        }
        finally
        {
            while (_input.Reader.TryRead(out var item)) item.Cancel?.Invoke(token);
        }
    }
}

using System.Text;
using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SerialMonitor.Ssh;

public sealed partial class SshSession : IDisposable, IAsyncDisposable
{
    private const int MaxInputLength = 65536;
    public const int MaxPasteLength = 1024 * 1024;
    private int _largePastePending;
    private readonly AuthenticatedConnection _connection;
    private readonly SecondaryLogins _logins = new();
    private SshClient _client => _connection.Client;
    private readonly ShellStream _shell;
    private readonly SshProfile _profile;
    private string _fingerprint => _connection.Pin;
    private AuthenticationMethod _auth => _connection.Auth;
    private sealed class PendingResize
    {
        public (uint Columns, uint Rows) Size;
    }

    private readonly Channel<(string? Text, PendingResize? Resize)> _input = Channel.CreateBounded<(string?, PendingResize?)>(128);
    private readonly Lock _inputGate = new();
    private PendingResize? _tailResize;
    private readonly Channel<bool> _available = Channel.CreateBounded<bool>(1);
    private readonly ManualResetEventSlim _drained = new(true);
    private readonly TaskCompletionSource _shellEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;

    public SshProfile Profile => _profile;
    public string HostFingerprint => _fingerprint;
    public bool TransportConnected => _client.IsConnected;
    public Task ShellEnded => _shellEnded.Task;
    public bool AcceptingInput => !_stopping && !ShellEnded.IsCompleted && _shell.CanWrite;

    public static bool IsNetworkError(Exception error) =>
        error is System.Net.Sockets.SocketException or SshConnectionException or SshOperationTimeoutException
            or EndOfStreamException or IOException { InnerException: System.Net.Sockets.SocketException };

    private SshSession(AuthenticatedConnection connection, ShellStream shell, SshProfile profile)
    {
        (_connection, _shell, _profile) = (connection, shell, profile);
        shell.DataReceived += OnData;
        shell.Closed += (_, _) => EndShell();
        _client.ErrorOccurred += (_, e) => EndShell(e.Exception);
        _available.Writer.TryWrite(true); // Include bytes received while requesting the PTY.
        if (!shell.CanWrite) EndShell();
    }

    // A channel can close with its transport still connected. Seal input
    // immediately, but let the reader drain the bytes that preceded EOF.
    private void EndShell(Exception? error = null)
    {
        _logins.Stop();
        _shellEnded.TrySetResult();
        _available.Writer.TryComplete(error);
    }

    private static ConnectionInfo Connection(SshProfile profile, AuthenticationMethod auth) =>
        new(profile.Host, profile.Port, profile.User, auth) { Timeout = TimeSpan.FromSeconds(15) };

    private Task<T> ConnectSecondaryAsync<T>(Func<ConnectionInfo, T> create, CancellationToken token) where T : BaseClient =>
        _logins.ConnectAsync(async ct =>
        {
            var client = create(Connection(_profile, _auth));
            try
            {
                client.HostKeyReceived += (_, e) => e.CanTrust = Fingerprint(e) == _fingerprint;
                await client.ConnectAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }, token);

    private static string Fingerprint(HostKeyEventArgs key) => $"{key.HostKeyName} SHA256:{key.FingerPrintSHA256}";

    public static async Task<SshSession> ConnectAsync(SshProfile profile, string secret, SshProfileStore store,
        Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm, int columns, int rows, CancellationToken token, string? reconnectPin = null)
    {
        var connection = await ConnectTerminalAsync(profile, secret, store, confirm, token, reconnectPin).ConfigureAwait(false);
        try
        {
            var shell = await OpenShellAsync(connection.Client, columns, rows, token).ConfigureAwait(false);
            return new(connection, shell, profile);
        }
        catch
        {
            connection.Dispose();
            // Cancelling the synchronous PTY request interrupts the SSH transport.
            // Preserve the caller's cancellation instead of reporting a network failure.
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal sealed class AuthenticatedConnection(SshClient client, string pin, PrivateKeyFile? key, AuthenticationMethod auth) : IDisposable
    {
        internal SshClient Client => client;
        internal string Pin => pin;
        internal AuthenticationMethod Auth => auth;

        public void Dispose()
        {
            try { client.Dispose(); }
            finally
            {
                auth.Dispose();
                key?.Dispose();
            }
        }
    }

    // Both the interactive terminal and the standalone serial share must verify
    // the host before authentication. Only the terminal needs a PTY.
    internal static async Task<AuthenticatedConnection> AuthenticateAsync(SshProfile profile, string secret, SshProfileStore store,
        Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm, CancellationToken token, string? reconnectPin)
    {
        if (!profile.IsValid()) throw new ArgumentException(nameof(profile));
        token.ThrowIfCancellationRequested();
        var key = profile.PrivateKeyPath is { } path ? new PrivateKeyFile(path, secret) : null;
        AuthenticationMethod auth = key is null ? new PasswordAuthenticationMethod(profile.User, secret)
            : new PrivateKeyAuthenticationMethod(profile.User, key);
        try
        {
            var pin = await store.PinAsync(profile, token).ConfigureAwait(false);
            if (reconnectPin is not null && pin != reconnectPin)
                throw new InvalidOperationException("SSH host key changed. Reconnect manually.");
            for (var attempt = 0; ; attempt++)
            {
                var client = new SshClient(Connection(profile, auth)) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
                string? rejected = null;
                client.HostKeyReceived += (_, args) =>
                {
                    args.CanTrust = false;
                    if (token.IsCancellationRequested) return;
                    var offered = Fingerprint(args);
                    if (offered == pin) args.CanTrust = true;
                    else rejected = offered;
                };
                try
                {
                    await client.ConnectAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return new(client, pin!, key, auth);
                }
                catch
                {
                    client.Dispose();
                    token.ThrowIfCancellationRequested();
                    // Reject before authentication. Prompt off the protocol thread, then
                    // reconnect once with the exact key that the user has verified.
                    if (rejected is not null && reconnectPin is not null)
                        throw new InvalidOperationException("SSH host key changed. Reconnect manually.");
                    if (attempt != 0 || rejected is null ||
                        !await store.VerifyAsync(profile, rejected, confirm, token).ConfigureAwait(false)) throw;
                    pin = rejected;
                }
            }
        }
        catch
        {
            auth.Dispose();
            key?.Dispose();
            throw;
        }
    }

    private static async Task<ShellStream> OpenShellAsync(SshClient client, int columns, int rows, CancellationToken token)
    {
        // SSH.NET opens the channel and requests the PTY synchronously. Interrupt
        // that wait off the cancelling thread, then join the disconnect before
        // disposing the client or handing a live shell to the caller.
        Task disconnect = Task.CompletedTask;
        ShellStream? shell = null;
        try
        {
            try
            {
                using var registration = token.Register(() => disconnect = Task.Run(client.Disconnect));
                token.ThrowIfCancellationRequested();
                shell = client.CreateShellStream("xterm-256color", Columns(columns), Rows(rows), 0, 0, 32768);
            }
            finally { await disconnect.ConfigureAwait(false); }
            token.ThrowIfCancellationRequested();
            return shell;
        }
        catch
        {
            shell?.Dispose();
            throw;
        }
    }

    private static uint Columns(int value) => (uint)Math.Clamp(value, 2, 1000);
    private static uint Rows(int value) => (uint)Math.Clamp(value, 1, 500);

    // A drag can produce hundreds of sizes while a PTY write is stalled.
    // Coalesce only adjacent sizes so a command still sees its original viewport.
    public bool Resize(int columns, int rows)
    {
        lock (_inputGate)
        {
            if (!AcceptingInput) return false;
            if (_tailResize is null)
            {
                var pending = new PendingResize();
                if (!_input.Writer.TryWrite((null, pending))) return false;
                _tailResize = pending;
            }
            _tailResize.Size = (Columns(columns), Rows(rows));
            return true;
        }
    }

    private bool QueueText(string data)
    {
        lock (_inputGate)
        {
            if (!AcceptingInput || !_input.Writer.TryWrite((data, null))) return false;
            _tailResize = null;
            return true;
        }
    }

    public bool TrySend(string data) => data.Length <= MaxInputLength && QueueText(data);

    // Keep a paste in one queue entry so later keystrokes cannot split it. Only
    // one oversized entry may be queued or in flight, even with a stalled PTY.
    public bool TryPaste(string data)
    {
        if (data.Length <= MaxInputLength) return TrySend(data);
        if (!AcceptingInput || PasteLength(data) > MaxPasteLength ||
            Interlocked.CompareExchange(ref _largePastePending, 1, 0) != 0) return false;
        if (QueueText(data)) return true;
        Volatile.Write(ref _largePastePending, 0);
        return false;
    }

    // xterm may wrap the normalized text in two six-character control sequences.
    public static int PasteLength(string data) =>
        data.StartsWith("\x1b[200~", StringComparison.Ordinal) && data.EndsWith("\x1b[201~", StringComparison.Ordinal)
            ? data.Length - 12 : data.Length;

    // ShellStream keeps its own growable buffer. Apply backpressure to this
    // connection's receive thread only, never to the UI, SFTP, or serial RX.
    private void OnData(object? sender, ShellDataEventArgs e)
    {
        _available.Writer.TryWrite(true);
        while (!_stopping && _shell.Length >= 512 * 1024)
        {
            _drained.Reset();
            if (!_stopping && _shell.Length >= 512 * 1024) _drained.Wait();
        }
    }

    private void Stop()
    {
        _stopping = true;
        _logins.Stop();
        _drained.Set();
        _input.Writer.TryComplete();
        _shellEnded.TrySetResult();
    }

    public async Task RunAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receive = ReceiveAsync(render, stop.Token);
        // A prefilled input queue can reach synchronous Flush before the
        // first await. Keep the coordinator free to cancel a blocked writer.
        var send = Task.Run(() => SendAsync(stop.Token), stop.Token);
        var completed = await Task.WhenAny(receive, send).ConfigureAwait(false);
        // Cancellation callbacks can complete both tasks inline before an
        // earlier registration has run. Close admission here, unconditionally.
        Stop();
        stop.Cancel();
        // Release a synchronous PTY flush and stop incoming data even when
        // the separate SFTP client still needs time to clean up a partial file.
        // An inline cancellation continuation may be on the UI thread.
        try
        {
            await Task.Run(() =>
            {
                // Closing the channel alone cannot interrupt a wait for the
                // peer's send window. Disconnect only this terminal's client.
                try { if (token.IsCancellationRequested && !send.IsCompleted) _client.Disconnect(); }
                finally { _shell.Dispose(); }
            }).ConfigureAwait(false);
        }
        finally
        {
            try { await Task.WhenAll(receive, send).ConfigureAwait(false); }
            catch (Exception) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && completed.IsCompletedSuccessfully) { }
        }
    }

    private async Task ReceiveAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken token)
    {
        var buffer = new byte[32768];
        while (true)
        {
            while (_shell.DataAvailable)
            {
                token.ThrowIfCancellationRequested();
                var count = _shell.Read(buffer, 0, buffer.Length);
                _drained.Set();
                await render(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (!_shell.CanWrite || !await _available.Reader.WaitToReadAsync(token).ConfigureAwait(false)) return;
            _available.Reader.TryRead(out _);
        }
    }

    private async Task SendAsync(CancellationToken token)
    {
        await foreach (var input in _input.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (!AcceptingInput) continue;
            if (input.Text is null)
            {
                // Freeze the queued size before doing any blocking SSH work.
                (uint Columns, uint Rows) size;
                lock (_inputGate)
                {
                    if (_tailResize == input.Resize) _tailResize = null;
                    size = input.Resize!.Size;
                }
                _shell.ChangeWindowSize(size.Columns, size.Rows, 0, 0);
            }
            else
            {
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(input.Text);
                    const int blockSize = 32768;
                    for (var offset = 0; offset < bytes.Length; offset += blockSize)
                    {
                        token.ThrowIfCancellationRequested();
                        var count = Math.Min(blockSize, bytes.Length - offset);
                        await _shell.WriteAsync(bytes.AsMemory(offset, count), token).ConfigureAwait(false);
                    }
                    _shell.Flush();
                }
                finally
                {
                    if (input.Text.Length > MaxInputLength) Volatile.Write(ref _largePastePending, 0);
                }
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        Stop();
        _shell.DataReceived -= OnData;
        try { _shell.Dispose(); }
        finally
        {
            try { await _logins.DrainAsync().ConfigureAwait(false); }
            finally { _connection.Dispose(); }
        }
    }
}

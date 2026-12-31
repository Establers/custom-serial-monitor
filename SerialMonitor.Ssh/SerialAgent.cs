using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Renci.SshNet;

namespace SerialMonitor.Ssh;

public sealed record SerialAgentTarget(string InstanceId, string Port, long Generation, bool ReadOnly,
    bool IncludeLibrary = false, bool FullControl = false, bool TerminalOnly = false)
{
    public static SerialAgentTarget Terminal(string id, bool readOnly) => new(id, "", 0, readOnly, TerminalOnly: true);
}
public enum SerialAgentState { Waiting, Attached }
public enum SerialAgentError { Busy, UnsafeDirectory, PythonUnavailable, WorkerFailed, Disconnected }

public sealed class SerialAgentException(SerialAgentError error) : IOException(error.ToString())
{
    public SerialAgentError Error { get; } = error;
}

// Provides the same scoped worker to an existing Linux session without creating
// a shell, a terminal tab, or any listener on the Windows computer.
public sealed class SerialAgentConnection : IDisposable
{
    private readonly SshSession.AuthenticatedConnection _connection;
    private SerialAgentConnection(SshSession.AuthenticatedConnection connection) => _connection = connection;
    public string HostFingerprint => _connection.Pin;

    public static async Task<SerialAgentConnection> ConnectAsync(SshProfile profile, string secret, SshProfileStore store,
        Func<HostKeyPrompt, CancellationToken, Task<bool>> confirm, CancellationToken token, string? savedPin = null) =>
        new(await SshSession.AuthenticateAsync(profile, secret, store, confirm, token, savedPin).ConfigureAwait(false));

    public Task RunAsync(string executable, SerialAgentTarget target, Action<SerialAgentState> changed, CancellationToken token)
    {
        SerialAgent.CheckWorker(executable);
        return SerialAgent.RunAsync(_connection.Client, executable, target, changed, token);
    }

    public Task<LinuxSkillResult> InstallSkillAsync(LinuxSkillDestination destination, CancellationToken token) =>
        LinuxSkillInstaller.InstallAsync(_connection.Client, destination, token);

    public void Dispose() => _connection.Dispose();
}

public sealed partial class SshSession
{
    // Isolate flow control and shutdown from the interactive terminal. As with SFTP,
    // authenticate to the exact verified host without another prompt or saved key.
    public async Task ShareSerialAsync(string executable, SerialAgentTarget target,
        Action<SerialAgentState> changed, CancellationToken token)
    {
        SerialAgent.CheckWorker(executable);
        using var client = await ConnectSecondaryAsync(info =>
            new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(15) }, token).ConfigureAwait(false);
        await SerialAgent.RunAsync(client, executable, target, changed, token).ConfigureAwait(false);
    }
}

internal static class SerialAgent
{
    internal static void CheckWorker(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("Missing serialctl.exe.");
    }

    internal static string Resource(string file)
    {
        using var stream = typeof(SerialAgent).Assembly.GetManifestResourceStream($"SerialMonitor.Ssh.Agent.{file}")
            ?? throw new InvalidOperationException("Missing Linux agent resource.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    // Only shipped source enters the command. No label, terminal output, password,
    // device text or remote request is ever interpolated into a shell command.
    internal static string Bootstrap(bool terminalOnly = false)
    {
        // Fixed, separate Linux cache and listener. No target name enters the command.
        var mode = terminalOnly ? "TERMINAL_ONLY = True\n" : "";
        var source = "CLIENT_SOURCE = " + JsonSerializer.Serialize(mode + Resource("client.py")) + ".encode()\n" + mode + Resource("relay.py");
        return PythonCommand(source, relay: true);
    }

    internal static string PythonCommand(string source, bool relay = false)
    {
        static string Quote(string text) => "'" + text.Replace("'", "'\"'\"'") + "'";
        var name = relay ? "serial-monitor-relay" : "serial-monitor-install";
        return $"sh -c {Quote(Resource("linux-python.sh"))} {name} -I -u -c {Quote(source)}";
    }

    internal static ProcessStartInfo Worker(string executable, SerialAgentTarget target)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            ArgumentList =
            {
                "mcp", "--instance", target.InstanceId
            }
        };
        if (target.TerminalOnly)
        {
            if (target.FullControl || target.IncludeLibrary || target.Port != "" || target.Generation != 0 ||
                !target.InstanceId.StartsWith("instance-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(target.InstanceId[9..], "N", out _))
                throw new ArgumentException("A terminal share requires a dedicated terminal ID.");
            info.ArgumentList.Add("--share-terminal");
            if (target.ReadOnly) info.ArgumentList.Add("--read-only");
            return info;
        }
        if (target.FullControl)
        {
            if (target.ReadOnly) throw new ArgumentException("Full control cannot be read-only.");
            info.ArgumentList.Add("--share-full");
            return info;
        }
        info.ArgumentList.Add("--share-port");
        info.ArgumentList.Add(target.Port);
        info.ArgumentList.Add("--share-generation");
        info.ArgumentList.Add(target.Generation.ToString(CultureInfo.InvariantCulture));
        if (target.ReadOnly) info.ArgumentList.Add("--read-only");
        if (target.IncludeLibrary) info.ArgumentList.Add("--share-library");
        return info;
    }

    internal static async Task RunAsync(SshClient client, string executable, SerialAgentTarget target,
        Action<SerialAgentState> changed, CancellationToken token)
    {
        var bootstrap = Bootstrap(target.TerminalOnly);
        // SSH.NET's command cancellation can wait for a signal acknowledgement.
        // Never invoke those callbacks inline on a WinUI cancel/close event.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // SshCommand owns its input stream. Dispose both only after the
        // cancellation callback has finished disconnecting the transport.
        using var command = client.CreateCommand(bootstrap);
        Task cancel = Task.CompletedTask;
        using var forward = token.Register(() => cancel = stop.CancelAsync());
        Task disconnect = Task.CompletedTask;
        // Interrupt a synchronous SSH channel open or write off the dispatcher.
        using var registration = stop.Token.Register(() => disconnect = Task.Run(client.Disconnect));
        try
        {
            token.ThrowIfCancellationRequested();
            var execution = command.ExecuteAsync(stop.Token);
            Observe(execution);
            var input = command.CreateInputStream();
            var output = command.OutputStream;
            Observe(command.ExtendedOutputStream.CopyToAsync(Stream.Null, stop.Token));
            var signal = new byte[1];
            var count = await output.ReadAsync(signal, stop.Token).ConfigureAwait(false);
            if (count == 1 && signal[0] == 'D')
            {
                stop.CancelAfter(TimeSpan.FromMinutes(3));
                count = await output.ReadAsync(signal, stop.Token).ConfigureAwait(false);
            }
            if (count != 1 || signal[0] != 'R')
                throw new SerialAgentException(signal[0] switch
                {
                    (byte)'B' => SerialAgentError.Busy,
                    (byte)'P' => SerialAgentError.UnsafeDirectory,
                    _ => SerialAgentError.PythonUnavailable
                });
            stop.CancelAfter(Timeout.InfiniteTimeSpan);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                changed(SerialAgentState.Waiting);
                if (await output.ReadAsync(signal, stop.Token).ConfigureAwait(false) != 1 || signal[0] != 'C')
                    throw new SerialAgentException(SerialAgentError.Disconnected);
                token.ThrowIfCancellationRequested();
                changed(SerialAgentState.Attached);
                await RelayAsync(Worker(executable, target), output, input, stop.Token).ConfigureAwait(false);
                // Acknowledge the previous client only after its worker and streams
                // have stopped. The SSH exec and Linux lock stay open across calls.
                await input.WriteAsync(new byte[4], stop.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            await forward.DisposeAsync().ConfigureAwait(false);
            await cancel.ConfigureAwait(false);
            await registration.DisposeAsync().ConfigureAwait(false);
            await disconnect.ConfigureAwait(false);
        }
    }

    private static void Observe(Task task) => _ = task.ContinueWith(t => _ = t.Exception,
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static async Task RelayAsync(ProcessStartInfo info, Stream remote, Stream input, CancellationToken token)
    {
        using var worker = Process.Start(info) ?? throw new SerialAgentException(SerialAgentError.WorkerFailed);
        try
        {
            var fromLinux = ReadFramesAsync(remote, worker.StandardInput.BaseStream, token);
            var fromWindows = WriteFramesAsync(worker.StandardOutput.BaseStream, input, token);
            Observe(fromLinux);
            Observe(fromWindows);
            Observe(worker.StandardError.BaseStream.CopyToAsync(Stream.Null, token));
            var done = await Task.WhenAny(fromLinux, fromWindows).WaitAsync(token).ConfigureAwait(false);
            await done.ConfigureAwait(false);
            if (done != fromLinux) throw new SerialAgentException(SerialAgentError.WorkerFailed);
            worker.StandardInput.Close();
            await fromWindows.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    // The framing belongs only to the private SSH channel. Linux clients and
    // serialctl use ordinary MCP stdio. Zero is the end of one client session.
    private const int FrameSize = 32768;

    internal static async Task ReadFramesAsync(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = new byte[FrameSize];
        while (true)
        {
            await source.ReadExactlyAsync(buffer.AsMemory(0, 4), token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(buffer);
            if (length == 0) return;
            if (length is < 0 or > FrameSize) throw new InvalidDataException("Invalid SSH share frame length.");
            await source.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            await destination.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
        }
    }

    internal static async Task WriteFramesAsync(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = new byte[4 + FrameSize];
        while (true)
        {
            var length = await source.ReadAsync(buffer.AsMemory(4), token).ConfigureAwait(false);
            if (length == 0) return;
            BinaryPrimitives.WriteInt32BigEndian(buffer, length);
            await destination.WriteAsync(buffer.AsMemory(0, length + 4), token).ConfigureAwait(false);
        }
    }
}

using System.Text;
using System.Text.Json;
using Renci.SshNet;

namespace SerialMonitor.Ssh;

public enum LinuxSkillResult { Installed, Updated, Current, Conflict, Unsafe, Busy, PythonUnavailable, Failed }
public enum LinuxSkillDestination { Agents, Claude }

internal static class LinuxSkillInstaller
{
    // Send data on stdin. Neither credentials, target IDs nor remote paths are
    // part of the skill or interpolated into the fixed Linux command.
    internal static byte[] Payload(LinuxSkillDestination destination)
    {
        const string prefix = "SerialMonitor.Ssh.Agent.references.";
        var references = typeof(LinuxSkillInstaller).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(name => name[prefix.Length..], name => SerialAgent.Resource("references." + name[prefix.Length..]));
        var json = JsonSerializer.Serialize(new
        {
            destination = destination switch
            {
                LinuxSkillDestination.Agents => "agents",
                LinuxSkillDestination.Claude => "claude",
                _ => throw new ArgumentOutOfRangeException(nameof(destination))
            },
            skill = SerialAgent.Resource("SKILL.md"),
            ui = SerialAgent.Resource("openai.yaml"),
            references
        });
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (bytes.Length > 65536) throw new InvalidDataException("Linux skill payload too large.");
        return bytes;
    }

    internal static async Task<LinuxSkillResult> InstallAsync(SshClient client, LinuxSkillDestination destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var payload = Payload(destination);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        // An account without Python may need a one-time runtime download.
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        // The active relay, if any, keeps its own exec channel on this connection.
        using var command = client.CreateCommand(SerialAgent.PythonCommand(SerialAgent.Resource("install_skill.py")));
        var run = command.ExecuteAsync(deadline.Token);
        var buffer = new byte[64];
        var output = ReadResultAsync(command.OutputStream, buffer, deadline.Token);
        var errors = command.ExtendedOutputStream.CopyToAsync(Stream.Null, deadline.Token);
        var completed = Task.WhenAll(run, output, errors);
        try
        {
            using (var input = command.CreateInputStream())
                await input.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
            await completed.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            _ = completed.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await deadline.CancelAsync().ConfigureAwait(false);
            throw;
        }
        if (command.ExitStatus == 127) return LinuxSkillResult.PythonUnavailable;
        if (command.ExitStatus != 0) return LinuxSkillResult.Failed;
        var count = await output.ConfigureAwait(false);
        if (count == buffer.Length) return LinuxSkillResult.Failed;
        return Encoding.ASCII.GetString(buffer, 0, count).TrimEnd('\r', '\n') switch
        {
            "serial-monitor-ssh:installed" => LinuxSkillResult.Installed,
            "serial-monitor-ssh:updated" => LinuxSkillResult.Updated,
            "serial-monitor-ssh:current" => LinuxSkillResult.Current,
            "serial-monitor-ssh:conflict" => LinuxSkillResult.Conflict,
            "serial-monitor-ssh:unsafe" => LinuxSkillResult.Unsafe,
            "serial-monitor-ssh:busy" => LinuxSkillResult.Busy,
            _ => LinuxSkillResult.Failed
        };
    }

    private static async Task<int> ReadResultAsync(Stream source, byte[] buffer, CancellationToken token)
    {
        var count = await source.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
        if (count == buffer.Length) await source.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
        return count;
    }
}

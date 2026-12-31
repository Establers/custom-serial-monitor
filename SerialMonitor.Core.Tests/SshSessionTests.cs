using System.Text;
using System.Text.Json;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private SshProfileStore Store => new(_root.FullName);
    private static readonly SshProfile Board = new("board", "board.local", 22, "root", null);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Task<bool> Accept(HostKeyPrompt _, CancellationToken token) => Task.FromResult(true);
    private static Task<bool> Deny(HostKeyPrompt _, CancellationToken token) => Task.FromResult(false);
    public void Dispose() => _root.Delete(true);

    [Fact]
    public async Task FavoritesContainOnlyConnectionMetadata()
    {
        await Store.SaveFavoriteAsync(Board, Token);
        var data = await File.ReadAllTextAsync(_root.GetFiles("*.json", SearchOption.AllDirectories).Single().FullName, Token);
        Assert.Equal(["Name", "Host", "Port", "User", "PrivateKeyPath"],
            JsonDocument.Parse(data).RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(Board, Assert.Single(await Store.FavoritesAsync(Token)));
        Store.RemoveFavorite(Board);
        Assert.Empty(await Store.FavoritesAsync(Token));
        Assert.True((Board with { Host = "::1" }).IsValid());
        Assert.False((Board with { Host = "root@board" }).IsValid());
        Assert.False((Board with { User = "root\r" }).IsValid());
        Assert.False((Board with { Port = 65536 }).IsValid());
        Assert.False((Board with { PrivateKeyPath = "../key" }).IsValid());
    }

    [Fact]
    public async Task QuickCommandsAreExplicitSingleLinesScopedToTheLogin()
    {
        var command = new SshCommand("status", "systemctl status myapp");
        await Store.SaveCommandAsync(Board, command, Token);
        Assert.Empty(await Store.FavoritesAsync(Token));
        Assert.Empty(await Store.CommandsAsync(Board with { Port = 8022 }, Token));
        Assert.Empty(await Store.CommandsAsync(Board with { User = "guest" }, Token));
        Assert.Equal(command, Assert.Single(await Store.CommandsAsync(Board with { Name = "alias" }, Token)));
        await Store.SaveCommandAsync(Board, command with { Text = "uptime" }, Token);
        Assert.Equal("uptime", Assert.Single(await Store.CommandsAsync(Board, Token)).Text);
        Assert.False((command with { Text = "uptime\rreboot" }).IsValid());
        Assert.False((command with { Text = "ls\u001b[A" }).IsValid());
        Store.RemoveCommand(Board, command);
        Assert.Empty(await Store.CommandsAsync(Board, Token));
    }

    [Fact]
    public async Task QuickCommandFavoritesRoundTripWithoutMixingLoginsOrOverwritingOtherTabs()
    {
        const string chain = "hostname && uptime && df -h";
        var legacy = System.Text.Json.JsonSerializer.Deserialize<SshCommand>(
            """{"Name":"Board","Text":"hostname && uptime && df -h"}""")!;
        var starred = System.Text.Json.JsonSerializer.Deserialize<SshCommand>(
            """{"Name":"Board","Text":"hostname && uptime && df -h","Favorite":true}""")!;
        var other = new SshCommand("Apps", "ps");
        Assert.Equal(new SshCommand("Board", chain), legacy);
        await Store.SaveCommandAsync(Board, legacy, Token);
        await Store.SaveCommandAsync(Board, other, Token);
        Assert.True(await Store.TryChangeCommandAsync(Board, legacy, starred, Token));
        var reopened = await Store.CommandsAsync(Board with { Name = "alias" }, Token);
        Assert.Equal([starred, other], reopened);
        Assert.Empty(await Store.CommandsAsync(Board with { User = "second" }, Token));
        Assert.False(await Store.TryChangeCommandAsync(Board, legacy, legacy with { Text = "stale" }, Token));
        Assert.True(await Store.TryChangeCommandAsync(Board, starred, legacy, Token));
        Assert.Equal([other, legacy], await Store.CommandsAsync(Board, Token));
    }

    [Fact]
    public async Task QuickCommandPanelsCannotReplaceOrDeleteAnotherTabsEdits()
    {
        var first = new SshCommand("Status", "uptime");
        var next = first with { Text = "df -h" };
        Assert.True(await Store.TryChangeCommandAsync(Board, null, first, Token));
        Assert.False(await Store.TryChangeCommandAsync(Board, null, next, Token));
        Assert.True(await Store.TryChangeCommandAsync(Board, first, next, Token));
        Assert.False(await Store.TryChangeCommandAsync(Board, first, first, Token));
        Assert.False(await Store.TryChangeCommandAsync(Board, first, null, Token));
        Assert.Equal(next, Assert.Single(await Store.CommandsAsync(Board, Token)));
        Assert.True(await Store.TryChangeCommandAsync(Board, next, null, Token));
        Assert.False(await Store.TryChangeCommandAsync(Board, next, first, Token));
        Assert.Empty(await Store.CommandsAsync(Board, Token));
    }

    [Fact]
    public async Task TrustIsPerHostAndPortAndStaleDecisionsCannotReplacePins()
    {
        Assert.False(await Store.VerifyAsync(Board, "one", Deny, Token));
        Assert.False(await Store.VerifyAsync(Board, "one", async (prompt, token) =>
        {
            Assert.Null(prompt.Previous);
            Assert.True(await Store.VerifyAsync(Board, "two", Accept, token));
            return true;
        }, Token));
        Assert.True(await Store.VerifyAsync(Board with { Host = "BOARD.local", User = "alice" }, "two", Deny, Token));
        Assert.False(await Store.VerifyAsync(Board with { Port = 23 }, "two", Deny, Token));
        Assert.False(await Store.VerifyAsync(Board, "changed", Deny, Token));
        Assert.True(await Store.VerifyAsync(Board, "changed", (prompt, token) =>
        {
            Assert.Equal("two", prompt.Previous);
            return Task.FromResult(true);
        }, Token));
        Assert.False(await Store.VerifyAsync(Board, "two", Deny, Token));
    }

    public static bool Loopback => Environment.GetEnvironmentVariable("SM_TEST_SSH_PORT") is not null;
    private static string Setting(string name) => Environment.GetEnvironmentVariable("SM_TEST_SSH_" + name)!;
    private static SshProfile Target => new("test", "127.0.0.1", int.Parse(Setting("PORT")), "test", null);
    private const string Skip = "Run scripts/test_ssh_loopback.py to provide an isolated SSH server.";

    [Theory]
    [InlineData(LinuxSkillDestination.Agents, "agents")]
    [InlineData(LinuxSkillDestination.Claude, "claude")]
    public void LinuxSkillPayloadHasOnlyTheClientSelectorAndBundledTextFiles(LinuxSkillDestination destination, string selector)
    {
        var bytes = LinuxSkillInstaller.Payload(destination);
        Assert.InRange(bytes.Length, 1, 65536);
        Assert.Equal((byte)'\n', bytes[^1]);
        using var payload = JsonDocument.Parse(bytes);
        Assert.Equal(4, payload.RootElement.EnumerateObject().Count());
        Assert.Equal(selector, payload.RootElement.GetProperty("destination").GetString());
        Assert.StartsWith("---\nname: serial-monitor-ssh\n", payload.RootElement.GetProperty("skill").GetString());
        Assert.StartsWith("interface:\n", payload.RootElement.GetProperty("ui").GetString());
        var references = payload.RootElement.GetProperty("references");
        Assert.Equal(["automation.md", "firmware-notes.md", "firmware.md", "serial.md", "terminal.md"],
            references.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal).ToArray());
        foreach (var guide in references.EnumerateObject())
        {
            Assert.Contains($"(references/{guide.Name})", payload.RootElement.GetProperty("skill").GetString());
            Assert.StartsWith("# ", guide.Value.GetString());
        }
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackInstallUsesSeparateChannelAndDoesNotEndTheActiveShare()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var session = await SerialAgentConnection.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, token);
        Assert.Equal(LinuxSkillResult.Installed, await session.InstallSkillAsync(LinuxSkillDestination.Agents, token));
        var ready = new TaskCompletionSource<SerialAgentState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sentinel = Path.Combine(_root.FullName, "not-a-worker");
        await File.WriteAllTextAsync(sentinel, "", token);
        var serving = session.RunAsync(sentinel, new SerialAgentTarget("test", "MOCK", 1, true),
            state => ready.TrySetResult(state), stop.Token);
        try
        {
            if (await Task.WhenAny(ready.Task, serving).WaitAsync(token) == serving) await serving;
            Assert.Equal(SerialAgentState.Waiting, await ready.Task.WaitAsync(token));
            Assert.Equal(LinuxSkillResult.Current, await session.InstallSkillAsync(LinuxSkillDestination.Agents, token));
            Assert.False(serving.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            try { await serving.WaitAsync(TimeSpan.FromSeconds(5), token); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackStandaloneShareVerifiesTheHostAndStopsWithoutClosingTheExistingShell()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var earlier = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SerialAgentConnection.ConnectAsync(
            Target, Setting("PASSWORD"), Store, Accept, token, "unexpected pin"));
        using var share = await SerialAgentConnection.ConnectAsync(Target, Setting("PASSWORD"), Store, Deny, token, earlier.HostFingerprint);
        Assert.Equal(earlier.HostFingerprint, share.HostFingerprint);
        var sentinel = Path.Combine(_root.FullName, "no-client-attached");
        await File.WriteAllTextAsync(sentinel, "", token);
        var ready = new TaskCompletionSource<SerialAgentState>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var serving = share.RunAsync(sentinel, new SerialAgentTarget("test", "MOCK", 1, true),
            state => ready.TrySetResult(state), stop.Token);
        if (await Task.WhenAny(ready.Task, serving).WaitAsync(token) == serving) await serving;
        Assert.Equal(SerialAgentState.Waiting, await ready.Task.WaitAsync(token));
        await stop.CancelAsync();
        try { await serving.WaitAsync(TimeSpan.FromSeconds(5), token); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        Assert.True(earlier.TransportConnected);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackCancellationInterruptsChannelOpenAndClosesTheTransport()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var slow = Target with { Port = int.Parse(Setting("SLOW_PORT")) };
        var pending = SshSession.ConnectAsync(slow, Setting("PASSWORD"), Store, Accept, 80, 24, cancel.Token);
        while (!File.Exists(Path.Combine(Setting("ROOT"), "opening")))
        {
            if (pending.IsCompleted) await pending;
            await Task.Delay(10, timeout.Token);
        }
        cancel.Cancel();
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(3), timeout.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
        while (!File.Exists(Path.Combine(Setting("ROOT"), "disconnected")))
            await Task.Delay(10, timeout.Token);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackRejectsChangedKeyAndWrongPassword()
    {
        Assert.True(await Store.VerifyAsync(Target, "previous", Accept, Token));
        HostKeyPrompt? seen = null;
        await Assert.ThrowsAnyAsync<Exception>(() => SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store,
            (prompt, _) => { seen = prompt; return Task.FromResult(false); }, 80, 24, Token));
        Assert.Equal("previous", seen?.Previous);
        Assert.Equal("ssh-ed25519 " + Setting("PIN"), seen!.Fingerprint);
        await Assert.ThrowsAnyAsync<Exception>(() => SshSession.ConnectAsync(Target, "wrong", Store, Accept, 80, 24, Token));
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Deny, 80, 24, Token);
        Assert.False(session.TrySend(new string('a', 65537)));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("disconnect")]
    [InlineData("abort")]
    public async Task LoopbackTransportLossEndsIdleShellAndAllowsReconnect(string action)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        using (var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, stop.Token))
        {
            var shell = session.RunAsync((_, _) => Task.CompletedTask, stop.Token);
            Assert.True(session.TrySend(action));
            var error = await Record.ExceptionAsync(() => shell.WaitAsync(TimeSpan.FromSeconds(5), stop.Token));
            Assert.True(error is null or Renci.SshNet.Common.SshException or IOException or System.Net.Sockets.SocketException,
                error?.ToString());
            Assert.False(session.TrySend("stale"));
        }

        using var next = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Deny, 80, 24, stop.Token);
        Assert.True(next.TrySend("exit\r"));
        await next.RunAsync((_, _) => Task.CompletedTask, stop.Token);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackResizeBurstsLeaveRoomForInputAndPreserveItsOrder()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, stop.Token);

        // Hold the sender back until both drags are queued, as with a stalled PTY.
        for (var i = 0; i < 512; i++) Assert.True(session.Resize(80 + i % 50, 24));
        Assert.True(session.Resize(96, 24));
        Assert.True(session.TrySend("A"));
        for (var i = 0; i < 512; i++) Assert.True(session.Resize(96, 24 + i % 20));
        Assert.True(session.Resize(96, 32));
        Assert.True(session.TryPaste("B"));

        const string expected = "xterm-256color (80, 24)\nresize 96 24\nAresize 96 32\nB";
        var received = new StringBuilder();
        await session.RunAsync((bytes, _) =>
        {
            received.Append(Encoding.ASCII.GetString(bytes.Span));
            Assert.StartsWith(received.ToString(), expected);
            if (received.Length == expected.Length) Assert.True(session.TrySend("exit\r"));
            return Task.CompletedTask;
        }, stop.Token);
        Assert.Equal(expected, received.ToString());
        Assert.False(session.Resize(80, 24));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackPasteIsBoundedAndDoesNotInterleaveOrDisconnect()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, stop.Token);
        var text = new string('a', 65535) + "😀";
        var framed = "\x1b[200~" + text + "\r한글\x1b[201~";
        Assert.False(session.TryPaste(new string('x', SshSession.MaxPasteLength + 1)));
        Assert.True(session.TryPaste(framed));
        Assert.False(session.TryPaste(text)); // Only one large paste can be pending.
        Assert.True(session.TrySend("!"));
        var expected = Encoding.UTF8.GetBytes("xterm-256color (80, 24)\n" + framed + "!" + text);
        var count = 0;
        var queued = false;
        await session.RunAsync((bytes, token) =>
        {
            Assert.True(bytes.Span.SequenceEqual(expected.AsSpan(count, bytes.Length)));
            count += bytes.Length;
            if (!queued && count >= expected.Length - Encoding.UTF8.GetByteCount(text))
            {
                queued = true;
                Assert.True(session.TryPaste(text));
            }
            if (count == expected.Length) Assert.True(session.TrySend("exit\r"));
            return Task.CompletedTask;
        }, stop.Token);
        Assert.Equal(expected.Length, count);
        Assert.False(session.TryPaste(text));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackSlowRendererDrainsLargeBurstInOrder()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, stop.Token);
        const int expected = 2 * 1024 * 1024;
        var bytes = 0;
        var ready = false;
        await session.RunAsync(async (output, token) =>
        {
            if (!ready)
            {
                if (output.Span.Contains((byte)'\n'))
                {
                    ready = true;
                    Assert.True(session.TrySend("flood"));
                }
                return;
            }
            Assert.False(output.Span.ContainsAnyExcept((byte)'x'));
            bytes += output.Length;
            await Task.Delay(5, token);
            if (bytes == expected) Assert.True(session.TrySend("exit\r"));
        }, stop.Token);
        Assert.Equal(expected, bytes);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackStalledRendererCanBeCancelledWhileSftpIsResponsive()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        var profile = Target with { PrivateKeyPath = Setting("KEY") };
        using var session = await SshSession.ConnectAsync(profile, Setting("PASSWORD"), Store, Accept, 80, 24, stop.Token);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var console = session.RunAsync(async (_, token) =>
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, stop.Token);
        await stalled.Task.WaitAsync(stop.Token);
        Assert.True(session.TrySend("flood"));
        using var files = await session.OpenFilesAsync(stop.Token);
        Assert.Contains((await files.ListAsync(null, stop.Token)).Entries, entry => entry.Name == "logs");
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => console.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(session.TrySend("stale"));
        Assert.False(session.Resize(120, 55));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("KEY")]
    [InlineData("RSA_KEY")]
    [InlineData(null)]
    public async Task LoopbackInteractiveShell(string? key)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        var profile = Target with { PrivateKeyPath = key is not null ? Setting(key) : null };
        using var session = await SshSession.ConnectAsync(profile, Setting("PASSWORD"), Store, Accept, 100, 32, stop.Token);
        Assert.Equal(profile, session.Profile);
        using var received = new MemoryStream();
        var stage = 0;
        await session.RunAsync((bytes, token) =>
        {
            received.Write(bytes.Span);
            var text = Encoding.UTF8.GetString(received.ToArray());
            if (stage == 0 && text.Contains("xterm-256color (100, 32)"))
            {
                stage++;
                session.Resize(93, 22);
            }
            if (stage == 1 && text.Contains("resize 93 22"))
            {
                stage++;
                Assert.True(session.TrySend("상태\u001b[A\r"));
            }
            if (stage == 2 && text.Contains("상태\u001b[A\r"))
            {
                stage++;
                Assert.True(session.TrySend("exit\r"));
            }
            return Task.CompletedTask;
        }, stop.Token);
        Assert.Equal(3, stage);
        Assert.False(session.TrySend("stale"));
    }
}

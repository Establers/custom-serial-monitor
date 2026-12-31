using System.Diagnostics;
using System.Text;

namespace SerialMonitor.WinUI.Tests;

public sealed class LocalTerminalSessionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Cleanup = TimeSpan.FromSeconds(30);
    private static LocalProfile Cmd(string? directory = null) =>
        new(LocalShell.Installed().Single(shell => shell.Kind == ShellKind.CommandPrompt) with { Arguments = "/d /q" },
            directory ?? Path.GetTempPath());

    [Fact]
    public void EmptyFolderUsesApplicationDirectoryAndEmptyNameUsesShell()
    {
        var profile = Cmd("");
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.TrimEndingDirectorySeparator(profile.WorkingDirectory));
        Assert.Equal(profile.Shell.Name, profile.Caption);
        Assert.Equal("Build", (profile with { Name = "Build" }).Caption);
    }

    [Fact]
    public async Task ExitDoesNotWaitForeverForRendererThatNeverAcknowledges()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        var session = new LocalTerminalSession();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.RunAsync(Cmd(), 80, 24, (_, _) =>
        {
            ready.TrySetResult();
            return Task.Delay(Timeout.Infinite, timeout.Token);
        }, timeout.Token);
        try
        {
            await ready.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.True(session.TrySend("exit 9\r"));
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken));
            Assert.True(run.IsCompleted, "A stalled renderer kept an exited shell alive.");
            await Assert.ThrowsAsync<TimeoutException>(() => run);
            Assert.False(session.AcceptingInput);
        }
        finally { timeout.Cancel(); }
    }

    [Fact]
    public async Task InstalledWindowsShellsRenderUnicodeAndReturnAnExitCode()
    {
        var shells = LocalShell.Installed();
        Assert.Contains(shells, s => s.Name == "Windows PowerShell");
        foreach (var shell in shells.Where(s => s.Name is "PowerShell 7" or "Windows PowerShell" or "Git Bash"))
        {
            // Keep the developer's shell profiles and interactive command history out of the fixture.
            var args = shell.Name == "Git Bash"
                ? "--noprofile --norc -c \"echo 'Local 한글'; exit 12\""
                : "-NoProfile -NoLogo -Command \"Write-Output 'Local 한글'; exit 12\"";
            var profile = new LocalProfile(shell with { Arguments = args }, Path.GetTempPath());
            using var output = new MemoryStream();
            using var timeout = new CancellationTokenSource(Cleanup);
            var session = new LocalTerminalSession();
            var run = session.RunAsync(profile, 120, 28, (bytes, _) =>
            {
                output.Write(bytes.Span);
                return Task.CompletedTask;
            }, timeout.Token);
            try
            {
                Assert.Equal(12, await run.WaitAsync(Limit, TestContext.Current.CancellationToken));
                Assert.Contains("Local 한글", Encoding.UTF8.GetString(output.ToArray()));
            }
            finally { timeout.Cancel(); }
        }
    }

    [Fact]
    public async Task FullBracketedPasteLeavesRoomForKeysAndInterrupt()
    {
        var token = TestContext.Current.CancellationToken;
        using var timeout = new CancellationTokenSource(Cleanup);
        var session = new LocalTerminalSession();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profile = Cmd();
        // No command prompt consumes the pasted bytes. The only child is this sleeping test process.
        var sleeper = new LocalShell(ShellKind.WindowsPowerShell,
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoLogo -NoProfile -Command \"Write-Output 'TestReady'; Start-Sleep -Seconds 30\"");
        var run = session.RunAsync(profile with { Shell = sleeper }, 100, 30, (bytes, _) =>
        {
            if (Encoding.UTF8.GetString(bytes.Span).Contains("TestReady")) started.TrySetResult();
            return Task.CompletedTask;
        }, timeout.Token);
        try
        {
            await started.Task.WaitAsync(Limit, token);
            var paste = "\x1b[200~" + new string(' ', 1024 * 1024) + "\x1b[201~";
            Assert.True(session.TryPaste(paste));
            Assert.True(session.TrySend("x"));
            Assert.True(session.TrySend("\x03"));
            Assert.True(session.AcceptingInput);
        }
        finally
        {
            timeout.Cancel();
            try { await run.WaitAsync(Limit, token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task EmptyWorkingDirectoryStartsCmdInTheExecutableFolder()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        using var output = new MemoryStream();
        var session = new LocalTerminalSession();
        var profile = Cmd("");
        var run = session.RunAsync(profile with { Shell = profile.Shell with { Arguments = "/d /c cd" } },
            480, 26, (data, _) =>
            {
                output.Write(data.Span);
                return Task.CompletedTask;
            }, timeout.Token);
        try
        {
            Assert.Equal(0, await run.WaitAsync(Limit, TestContext.Current.CancellationToken));
            Assert.Contains(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                Encoding.UTF8.GetString(output.ToArray()), StringComparison.OrdinalIgnoreCase);
        }
        finally { timeout.Cancel(); }
    }

    [Fact]
    public async Task LargeOutputAndResizesDoNotLoseTheLastCommandOrReuseASession()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        var session = new LocalTerminalSession();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long received = 0;
        var final = "";
        var profile = Cmd();
        var run = session.RunAsync(profile, 100, 24, (bytes, _) =>
        {
            Assert.InRange(bytes.Length, 1, 65536);
            received += bytes.Length;
            var text = final + Encoding.UTF8.GetString(bytes.Span);
            final = text.Length > 2048 ? text[^2048..] : text;
            ready.TrySetResult();
            return Task.CompletedTask;
        }, timeout.Token);
        try
        {
            await ready.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = session.RunAsync(profile, 100, 24, (_, _) => Task.CompletedTask, timeout.Token);
            });
            Assert.True(session.TrySend("for /L %i in (1,1,12000) do @echo ROW-%i-ABCDEFGHIJKLMNOPQRSTUVWXYZ\r"));
            for (var i = 0; i < 1000; i++) Assert.True(session.Resize(80 + i % 40, 25 + i % 8));
            Assert.True(session.TrySend("set SAMPLE=TERMINAL\recho END-%SAMPLE%\rexit 42\r"));
            Assert.Equal(42, await run.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
            Assert.True(received > 128 * 1024, $"Only {received} bytes received");
            Assert.Contains("END-TERMINAL", final);
        }
        finally { timeout.Cancel(); }
    }

    [Fact]
    public async Task InteractiveCmdPreservesWorkingDirectoryInputAndLastFrame()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        var session = new LocalTerminalSession();
        var output = new MemoryStream();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = Directory.CreateTempSubdirectory("Local Console 한글 ");
        try
        {
            var run = session.RunAsync(Cmd(path.FullName), 140, 26, (data, _) =>
            {
                output.Write(data.Span);
                ready.TrySetResult();
                return Task.CompletedTask;
            }, timeout.Token);
            await ready.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.True(session.Resize(135, 30));
            Assert.True(session.TrySend("cd\r"));
            Assert.True(session.TryPaste("echo END-%COMSPEC%\r"));
            Assert.True(session.TrySend("exit 17\r"));
            Assert.Equal(17, await run.WaitAsync(Limit, TestContext.Current.CancellationToken));
            var text = Encoding.UTF8.GetString(output.ToArray());
            Assert.Contains(path.Name, text);
            Assert.Contains("END-" + Environment.GetEnvironmentVariable("COMSPEC"), text, StringComparison.OrdinalIgnoreCase);
            Assert.False(session.AcceptingInput);
            Assert.False(session.TrySend("echo stale"));
        }
        finally
        {
            timeout.Cancel();
            path.Delete();
        }
    }

    [Fact]
    public async Task CancelWithBlockedRendererStopsOnlyItsOwnShell()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new LocalTerminalSession();
        var survivor = other.RunAsync(Cmd(), 80, 24, (_, _) => Task.CompletedTask, timeout.Token);
        var session = new LocalTerminalSession();
        var run = session.RunAsync(Cmd(), 80, 24, (_, token) =>
        {
            blocked.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        }, cancel.Token);
        using var child = Process.GetProcessById(await session.Started.WaitAsync(Limit, TestContext.Current.CancellationToken));
        await other.Started.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await blocked.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.False(session.TryPaste(new string('x', 1024 * 1024 + 13)));
        Assert.True(session.TrySend("for /L %i in (1,1,50000) do @echo output-%i\r"));
        await Task.Delay(150, timeout.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit, TestContext.Current.CancellationToken));
        Assert.True(child.HasExited);
        Assert.True(other.TrySend("exit 33\r"));
        Assert.Equal(33, await survivor.WaitAsync(Limit, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RendererFailureReleasesProcessAndDoesNotHang()
    {
        using var timeout = new CancellationTokenSource(Cleanup);
        var session = new LocalTerminalSession();
        var run = session.RunAsync(Cmd(), 80, 24, (_, _) => throw new InvalidOperationException("renderer failed"), timeout.Token);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(Limit, TestContext.Current.CancellationToken));
        Assert.Equal("renderer failed", ex.Message);
        Assert.False(session.AcceptingInput);
    }

    [Fact]
    public async Task MissingDirectoryDoesNotLaunchOrFallBack()
    {
        var session = new LocalTerminalSession();
        var profile = Cmd(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => session.RunAsync(profile, 100, 32,
            (_, _) => throw new InvalidOperationException(), TestContext.Current.CancellationToken));
        Assert.True(session.Started.IsCanceled);
        Assert.False(session.AcceptingInput);
    }
}

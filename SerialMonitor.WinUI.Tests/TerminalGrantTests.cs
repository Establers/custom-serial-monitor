using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalGrantTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(12);
    private static readonly string Grid = """{"lines":["Choose"],"scrolled":false,"composing":false,"truncated":false,"applicationCursor":false}""";
    private static AutomationRequest Call(string operation, object args) =>
        new(operation, JsonSerializer.SerializeToElement(args, AutomationJson.Options));

    [Fact]
    public async Task CancellingAnUnresponsiveBrowserDoesNotAdmitMoreScripts()
    {
        var gate = new TerminalScreenReader();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new CancellationTokenSource();
        var calls = 0;
        Task<string> Read() { calls++; return pending.Task; }
        var first = gate.ReadAsync(Read, source.Token);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        for (var i = 0; i < 10; i++)
        {
            var error = await Assert.ThrowsAsync<AutomationException>(async () =>
                await gate.ReadAsync(Read, TestContext.Current.CancellationToken));
            Assert.Equal("busy", error.Code);
        }
        Assert.Equal(1, calls);
        pending.SetResult("late");
        Assert.Equal("new", await gate.ReadAsync(() => Task.FromResult("new"), TestContext.Current.CancellationToken));
    }

    private static async Task InSession(Func<LocalTerminalSession, CancellationToken, Task> test)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(Limit);
        var shell = LocalShell.Installed().Single(s => s.Kind == ShellKind.CommandPrompt) with { Arguments = "/q /d" };
        var session = new LocalTerminalSession();
        var run = session.RunAsync(new LocalProfile(shell, Path.GetTempPath()), 100, 20, (_, _) => Task.CompletedTask, cancel.Token);
        try
        {
            await session.Started.WaitAsync(Limit, TestContext.Current.CancellationToken);
            while (!session.Activity.Idle) await Task.Delay(25, cancel.Token);
            await test(session, cancel.Token);
        }
        finally
        {
            cancel.Cancel();
            try { await run.WaitAsync(Limit, TestContext.Current.CancellationToken); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task ImmediatelyClosingANewGrantDoesNotLeaveCmdInStartup()
    {
        var shell = LocalShell.Installed().Single(s => s.Kind == ShellKind.CommandPrompt) with { Arguments = "/q /d" };
        for (var i = 0; i < 5; i++)
        {
            using var cancel = new CancellationTokenSource(Limit);
            var session = new LocalTerminalSession();
            var run = session.RunAsync(new LocalProfile(shell, Path.GetTempPath()), 100, 20, (_, _) => Task.CompletedTask, cancel.Token);
            using var child = System.Diagnostics.Process.GetProcessById(await session.Started.WaitAsync(Limit, TestContext.Current.CancellationToken));
            try
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit, TestContext.Current.CancellationToken));
                Assert.True(child.HasExited);
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
    }

    [Fact]
    public Task GrantRequiresCurrentWindowTabAndUnscrolledScreen() => InSession(async (session, token) =>
    {
        var policy = new AutomationScopeState { Scope = AutomationScope.ReadOnly };
        var screen = Grid;
        var control = new TerminalGrant(session, policy, TerminalPermission.ReadWrite, "A", "CMD", _ => Task.FromResult(screen));
        var read = Call("terminal_read", new { terminalId = control.Id });
        Assert.Equal("permission_denied", (await control.HandleAsync(read, token)).Error?.Code);
        policy.Scope = AutomationScope.Full;
        var other = new TerminalGrant(session, policy, TerminalPermission.ReadOnly, "B", "CMD", _ => Task.FromResult(Grid));
        Assert.Equal("terminal_not_found", (await other.HandleAsync(read, token)).Error?.Code);
        var observed = await control.HandleAsync(read, token);
        Assert.True(observed.Data.GetProperty("canInput").GetBoolean());
        var request = Call("terminal_input", new { terminalId = control.Id, revision = observed.Data.String("revision"), key = "Tab", requestId = "scroll" });
        screen = Grid.Replace("\"scrolled\":false", "\"scrolled\":true", StringComparison.Ordinal);
        Assert.Equal("terminal_changed", (await control.HandleAsync(request, token)).Error?.Code);
        screen = Grid;
        session.ViewChanged();
        Assert.Equal("terminal_changed", (await control.HandleAsync(request, token)).Error?.Code);
        control.Revoke();
        Assert.Equal("permission_denied", (await control.HandleAsync(read, token)).Error?.Code);
        Assert.Equal("permission_denied", (await control.HandleAsync(request, token)).Error?.Code);
        other.Revoke();
    });

    [Fact]
    public Task ConcurrentInputAndManualEditCannotConsumeTheSameRead() => InSession(async (session, token) =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var grant = new TerminalGrant(session, new(), TerminalPermission.ReadWrite, "A", "CMD", async ct =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }
            return Grid;
        });
        var first = await grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id }), token);
        var revision = first.Data.String("revision");
        AutomationRequest Input(string requestId) =>
            Call("terminal_input", new { terminalId = grant.Id, revision, requestId, text = "pending" });
        var suspended = grant.HandleAsync(Input("one"), token);
        await entered.Task.WaitAsync(Limit, token);
        Assert.Equal("busy", (await grant.HandleAsync(Input("two"), token)).Error?.Code);
        Assert.True(session.TrySend("a"));
        release.SetResult();
        Assert.Equal("terminal_changed", (await suspended).Error?.Code);
        grant.Revoke();
    });

    [Fact]
    public Task ApprovalIsForTheRequestedFrameOnly() => InSession(async (session, token) =>
    {
        var approved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var snapshots = 0;
        var grant = new TerminalGrant(session, new(), TerminalPermission.Ask, "A", "CMD",
            _ => { snapshots++; return Task.FromResult(Grid); }, (_, _) =>
            {
                if (++calls == 1) return Task.FromResult(true);
                asked.TrySetResult();
                return approved.Task;
            });
        var first = await grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id }), token);
        var after = first.Data.String("revision");
        var read = grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id, after, waitMs = 5000 }), token);
        Assert.False(asked.Task.IsCompleted);
        session.ViewChanged();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        session.ViewChanged();
        approved.SetResult(true);
        Assert.Equal("terminal_changed", (await read).Error?.Code);
        Assert.Equal(1, snapshots);
        grant.Revoke();
    });

    [Fact]
    public Task WriterRechecksRevocationWithoutHoldingTheInputLock() => InSession(async (session, token) =>
    {
        var checkedAtWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var send = session.SendAgentAsync("must-not-be-written", session.Activity.Version, () => true, token, () =>
        {
            checkedAtWriter.TrySetResult();
            release.Wait(token);
            return false;
        });
        await checkedAtWriter.Task.WaitAsync(token);
        try { Assert.False(session.Activity.Idle); }
        finally { release.Set(); }
        Assert.False(await send);
        Assert.True(session.Activity.Idle);
    });

    [Fact]
    public Task OverloadRequiresExplicitResumeBeforeEnterOrPluginInput() => InSession(async (session, token) =>
    {
        Assert.False(session.TrySend(new string('x', 65537)));
        Assert.True(session.InputPaused);
        Assert.False(session.TrySend("\r"));
        Assert.False(await session.SendAgentAsync("\r", session.Activity.Version, () => true, token));
        Assert.False(session.Activity.Idle);
        var grant = new TerminalGrant(session, new(), TerminalPermission.ReadWrite, "A", "CMD", _ => Task.FromResult(Grid));
        var read = await grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id }), token);
        Assert.True(read.Data.GetProperty("inputPaused").GetBoolean());
        Assert.False(read.Data.GetProperty("canInput").GetBoolean());
        grant.Revoke();
        Assert.True(session.ResumeInput());
        Assert.False(session.InputPaused);
        Assert.True(session.TrySend("a"));
    });

    [Fact]
    public Task WaitIsCancelledWhenPermissionIsRevoked() => InSession(async (session, token) =>
    {
        var grant = new TerminalGrant(session, new(), TerminalPermission.ReadOnly, "A", "CMD", _ => Task.FromResult(Grid));
        var read = await grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id }), token);
        var after = read.Data.String("revision");
        var wait = grant.HandleAsync(Call("terminal_read", new { terminalId = grant.Id, after, waitMs = 15000 }), token);
        grant.Revoke();
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(2), token);
        Assert.False(result.Success);
        Assert.Equal(JsonValueKind.Null, result.Data.ValueKind);
    });

    [Fact]
    public Task TerminalPermissionDenialTimeoutAndCancellationDoNotReadTheScreen() => InSession(async (session, token) =>
    {
        var snapshots = 0;
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var grant = new TerminalGrant(session, new(), TerminalPermission.Ask, "A", "CMD",
            _ => { snapshots++; return Task.FromResult(Grid); }, (_, _) => decision.Task, approvalLimit: TimeSpan.FromMilliseconds(120));
        var read = Call("terminal_read", new { terminalId = grant.Id });
        var pending = grant.HandleAsync(read, token);
        Assert.Equal("busy", (await grant.HandleAsync(read, token)).Error?.Code);
        Assert.Equal("approval_timeout", (await pending).Error?.Code);
        decision.SetResult(false);
        Assert.Equal("permission_denied", (await grant.HandleAsync(read, token)).Error?.Code);
        decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = grant.HandleAsync(read, token);
        grant.Revoke();
        Assert.Equal("permission_denied", (await revoked).Error?.Code);
        decision.TrySetResult(true);
        Assert.Equal(0, snapshots);
    });

    [Fact]
    public Task TerminalPermissionOnlyApprovesTheDisplayedActionOnTheCurrentScreen() => InSession(async (session, token) =>
    {
        var prompts = new List<TerminalApproval>();
        var allow = true;
        var connected = true;
        var grant = new TerminalGrant(session, new(), TerminalPermission.Ask, "A", "CMD", _ => Task.FromResult(Grid),
            (request, _) =>
            {
                prompts.Add(request);
                if (request.IsInput && allow) session.ViewChanged();
                return Task.FromResult(allow);
            }, () => connected);
        var read = Call("terminal_read", new { terminalId = grant.Id });
        var revision = (await grant.HandleAsync(read, token)).Data.String("revision");
        AutomationRequest Input(string requestId) => Call("terminal_input", new
            { terminalId = grant.Id, revision, requestId, text = "sample", enter = true });
        allow = false;
        Assert.Equal("permission_denied", (await grant.HandleAsync(Input("no"), token)).Error?.Code);
        Assert.Equal("duplicate_request", (await grant.HandleAsync(Input("no"), token)).Error?.Code);
        Assert.Equal(2, prompts.Count);
        Assert.Equal(new TerminalApproval("sample", null, true), prompts[1]);
        allow = true;
        Assert.Equal("terminal_changed", (await grant.HandleAsync(Input("late"), token)).Error?.Code);
        connected = false;
        Assert.Equal("permission_denied", (await grant.HandleAsync(read, token)).Error?.Code);
        Assert.Equal(3, prompts.Count);
        grant.Revoke();
    });

    [Fact]
    public Task WriterRechecksAuthorizationBeforeCommitting() => InSession(async (session, token) =>
    {
        var calls = 0;
        var sent = await session.SendAgentAsync("no input", session.Activity.Version,
            () => Interlocked.Increment(ref calls) == 1, token);
        Assert.False(sent);
        Assert.Equal(2, calls);
    });
}

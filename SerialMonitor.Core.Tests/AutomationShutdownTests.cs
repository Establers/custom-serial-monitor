using System.Collections.Concurrent;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed class AutomationShutdownTests
{
    [Fact]
    public async Task StartupRemovesOnlyAbandonedTabRegistrations()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var id = "instance-" + Guid.NewGuid().ToString("N");
            await using var host = new AutomationPipeHost(id, (_, _) => throw new InvalidOperationException(), _ => { }, root.FullName);
            host.Start();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!host.IsListening) await Task.Delay(10, deadline.Token);

            string Write(string name, int pid, DateTimeOffset started, string? filename = null)
            {
                var path = Path.Combine(root.FullName, (filename ?? name) + ".json");
                var instance = new AutomationInstance(name, "serialmonitor-" + name, pid, started);
                File.WriteAllText(path, JsonSerializer.Serialize(instance, AutomationJson.Options));
                return path;
            }

            var previous = host.Instance.StartedAt.AddHours(-1);
            var gone = Write($"instance-{int.MaxValue}-{Guid.NewGuid():N}", int.MaxValue, previous);
            var reused = Write($"instance-{Guid.NewGuid():N}", Environment.ProcessId, previous);
            var other = Write($"instance-{Guid.NewGuid():N}", int.MaxValue, previous, $"instance-{Guid.NewGuid():N}");
            var custom = Write("instance-custom", int.MaxValue, previous);
            var invalid = Path.Combine(root.FullName, $"instance-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(invalid, "{}", token);

            Assert.Equal(host.Instance, Assert.Single(AutomationDiscovery.List(root.FullName)));
            Assert.True(File.Exists(gone));
            AutomationDiscovery.CleanupStale(root.FullName, token);
            Assert.False(File.Exists(gone));
            Assert.False(File.Exists(reused));
            Assert.True(File.Exists(other));
            Assert.True(File.Exists(custom));
            Assert.True(File.Exists(invalid));
            Assert.Equal(host.Instance, Assert.Single(AutomationDiscovery.List(root.FullName)));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DiscoveryWithdrawalFailureCanReportAndReenterStopWithoutStartingCleanupTwice()
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(AutomationShutdownTests), Guid.NewGuid().ToString("N"));
        var errors = new ConcurrentQueue<Exception>();
        Task? reentrant = null;
        var reports = 0;
        AutomationPipeHost? host = null;
        host = new("instance-" + Guid.NewGuid().ToString("N"), (_, _) => Task.FromResult(AutomationResponse.Ok(new { })), error =>
        {
            errors.Enqueue(error);
            // The GUI may respond to an automation error by starting shutdown.
            // Limit this callback to the first error so the regression cannot
            // overflow the stack if cleanup was not published before reporting.
            if (Interlocked.Increment(ref reports) == 1) reentrant = host!.StopAsync(default);
        }, root);
        try
        {
            host.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (AutomationDiscovery.List(root).Count == 0) await Task.Delay(5, deadline.Token);
            var descriptor = Path.Combine(root, host.Instance.InstanceId + ".json");
            File.Delete(descriptor);
            Directory.CreateDirectory(descriptor); // File.Delete must now fail.
            var stopping = host.StopAsync(default);
            await stopping.WaitAsync(deadline.Token);
            Assert.Same(stopping, reentrant);
            Assert.Same(stopping, host.StopAsync(default));
            Assert.Contains(errors, error => error is IOException or UnauthorizedAccessException);
            Assert.DoesNotContain(errors, error => error is ObjectDisposedException);
            await host.DisposeAsync();
        }
        finally
        {
            await host.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("status")]
    [InlineData("sequence_cancel")]
    public async Task StopWithdrawsDiscoveryAndRejectsNewWorkBeforeBlockedCancellationCallbacksFinish(string operation)
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(AutomationShutdownTests), Guid.NewGuid().ToString("N"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new TaskCompletionSource<AutomationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim(false);
        CancellationTokenRegistration registration = default;
        var calls = 0;
        var errors = new ConcurrentQueue<Exception>();
        var host = new AutomationPipeHost("instance-" + Guid.NewGuid().ToString("N"), (_, token) =>
        {
            Interlocked.Increment(ref calls);
            registration = token.Register(() => { callbackEntered.TrySetResult(); releaseCallback.Wait(TimeSpan.FromSeconds(15)); });
            entered.TrySetResult();
            return work.Task;
        }, errors.Enqueue, root);
        host.Start();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (AutomationDiscovery.List(root).Count == 0) await Task.Delay(5, startup.Token);
        var client = AutomationPipeClient.CallAsync(host.Instance, operation, new { }, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(AutomationDiscovery.List(root));
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StopAsync(deadline.Token));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(AutomationDiscovery.List(root));
            Assert.False(host.StopAsync(default).IsCompleted);
            foreach (var lateOperation in new[] { "status", "sequence_cancel" })
            {
                using var lateDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                await Record.ExceptionAsync(() => AutomationPipeClient.CallAsync(host.Instance, lateOperation, new { }, lateDeadline.Token));
            }
            Assert.Equal(1, calls);
            Assert.Empty(AutomationDiscovery.List(root));
        }
        finally
        {
            releaseCallback.Set();
            work.TrySetResult(AutomationResponse.Ok(new { }));
            await host.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            await Record.ExceptionAsync(() => client.WaitAsync(TimeSpan.FromSeconds(3)));
            registration.Dispose();
            await host.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        Assert.Empty(errors);
    }

    [Fact]
    public async Task PollingATabDoesNotBlockWithdrawalWhileItsProcessStaysAlive()
    {
        var root = Directory.CreateTempSubdirectory();
        var errors = new ConcurrentQueue<Exception>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var round = 0; round < 40; round++)
            {
                var id = "instance-" + Guid.NewGuid().ToString("N");
                await using var host = new AutomationPipeHost(id, (_, _) => throw new InvalidOperationException(), errors.Enqueue, root.FullName);
                host.Start();
                while (!host.IsListening) await Task.Delay(1, deadline.Token);

                var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var poll = Task.Run(() =>
                {
                    while (host.IsListening && !deadline.IsCancellationRequested)
                        if (AutomationDiscovery.List(root.FullName, id).Count > 0) seen.TrySetResult();
                }, deadline.Token);
                await seen.Task.WaitAsync(deadline.Token);
                await host.StopAsync(deadline.Token);
                await poll;
                Assert.Empty(errors);
                Assert.Empty(AutomationDiscovery.List(root.FullName, id));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task StopRacingStartupCannotRepublishDiscoveryOrLeaveTemporaryDescriptors()
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(AutomationShutdownTests), Guid.NewGuid().ToString("N"));
        var errors = new ConcurrentQueue<Exception>();
        try
        {
            for (var round = 0; round < 40; round++)
            {
                await using var host = new AutomationPipeHost("instance-" + Guid.NewGuid().ToString("N"),
                    (_, _) => Task.FromResult(AutomationResponse.Ok(new { })), errors.Enqueue, root);
                host.Start();
                if (round % 2 == 0) await Task.Yield();
                await host.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Empty(AutomationDiscovery.List(root));
                Assert.Empty(Directory.EnumerateFiles(root));
            }
            Assert.Empty(errors);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ClientDisconnectInTheMiddleOfALargeReplyCannotFaultHostShutdown()
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(AutomationShutdownTests), Guid.NewGuid().ToString("N"));
        var errors = new ConcurrentQueue<Exception>();
        var host = new AutomationPipeHost("instance-" + Guid.NewGuid().ToString("N"),
            (_, _) => Task.FromResult(AutomationResponse.Ok(new { commands = new string('X', 2 * 1024 * 1024) })), errors.Enqueue, root);
        try
        {
            host.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<IOException>(() =>
                AutomationPipeClient.CallAsync(host.Instance, "list_commands", new { }, timeout.Token));
            await host.StopAsync(timeout.Token);
            await host.DisposeAsync();
            Assert.Empty(errors);
        }
        finally
        {
            await host.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false, "status")]
    [InlineData(true, "status")]
    [InlineData(false, "sequence_cancel")]
    [InlineData(true, "sequence_cancel")]
    public async Task StopDeadlineBoundsANonCooperativeHandlerAndAllowsSafeLateCleanup(bool lateFailure, string operation)
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(AutomationShutdownTests), Guid.NewGuid().ToString("N"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AutomationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentQueue<Exception>();
        CancellationToken requestToken = default;
        var host = new AutomationPipeHost("instance-" + Guid.NewGuid().ToString("N"), (_, token) =>
        {
            requestToken = token;
            entered.TrySetResult();
            return release.Task; // Deliberately ignore cancellation.
        }, errors.Enqueue, root);
        host.Start();
        var client = AutomationPipeClient.CallAsync(host.Instance, operation, new { }, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StopAsync(deadline.Token).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(requestToken.IsCancellationRequested);
            Assert.Empty(AutomationDiscovery.List(root));
            var cleanup = host.StopAsync(default);
            Assert.False(cleanup.IsCompleted);
            if (lateFailure) release.SetException(new InvalidOperationException("Late handler failure"));
            else release.SetResult(new(true, System.Text.Json.JsonSerializer.SerializeToElement(new { })));
            await cleanup.WaitAsync(TimeSpan.FromSeconds(3));
            await host.DisposeAsync(); // Repeated stop/disposal must share completed cleanup.
            await Record.ExceptionAsync(() => client.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.DoesNotContain(errors, error => error is ObjectDisposedException);
            if (lateFailure) Assert.Contains(errors, error => error.Message == "Late handler failure");
            else Assert.Empty(errors);
        }
        finally
        {
            release.TrySetCanceled();
            await host.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            await Record.ExceptionAsync(() => client);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalPermissionSettingsTests
{
    [Fact]
    public async Task AnotherRunningWindowObservesGrantAndRevocation()
    {
        var dir = Directory.CreateTempSubdirectory("SharedAccess");
        try
        {
            TerminalAccessSettings Open() => new(new WindowAutomationPolicy(
                new AutomationScopeStore(Path.Combine(dir.FullName, "window.txt"))), dir.FullName);
            using var a = Open();
            using var b = Open();
            await Task.WhenAll(a.Loaded, b.Loaded);
            var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            b.Changed += () =>
            {
                if (b.Mode == TerminalPermission.ReadWrite) enabled.TrySetResult();
                else if (enabled.Task.IsCompleted && b.Mode is null) revoked.TrySetResult();
            };
            await a.SetAsync(TerminalPermission.ReadWrite);
            await enabled.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            var valid = b.CaptureValidation();
            Assert.True(valid());
            await a.SetAsync(null);
            Assert.False(valid());
            await revoked.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            Assert.Null(b.Mode);
            await a.SetAsync(TerminalPermission.ReadWrite);
            Assert.False(valid());
        }
        finally
        {
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task FailedReplacementDoesNotRestoreRevokedPermissionAfterRestart()
    {
        var dir = Directory.CreateTempSubdirectory("Revocation");
        try
        {
            var policy = new WindowAutomationPolicy(new AutomationScopeStore(Path.Combine(dir.FullName, "window.txt")));
            using var first = new TerminalAccessSettings(policy, dir.FullName);
            await first.Loaded;
            await first.SetAsync(TerminalPermission.ReadWrite);
            var reported = false;
            first.Changed += () => reported |= first.SaveFailed;
            using (File.OpenRead(Path.Combine(dir.FullName, "terminal-access.txt")))
                await first.SetAsync(null);
            Assert.True(reported);
            Assert.Null(first.Mode);
            Assert.True(first.SaveFailed);
            using var next = new TerminalAccessSettings(policy, dir.FullName);
            await next.Loaded;
            Assert.Null(next.Mode);
            await first.SetAsync(null);
            Assert.False(first.SaveFailed);
        }
        finally
        {
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task TerminalPermissionIsOffByDefaultThenPersistsUntilDisabled()
    {
        var directory = Directory.CreateTempSubdirectory("TerminalPermissions");
        var path = directory.FullName;
        var file = Path.Combine(path, "terminal-access.txt");
        try
        {
            var window = new WindowAutomationPolicy(new AutomationScopeStore(Path.Combine(path, "window.txt")));
            async Task<TerminalAccessSettings> Open()
            {
                var settings = new TerminalAccessSettings(window, path);
                await settings.Loaded;
                return settings;
            }
            using var prefs = await Open();
            Assert.Null(prefs.Mode);
            foreach (var mode in Enum.GetValues<TerminalPermission>())
            {
                await prefs.SetAsync(mode);
                using var reopened = await Open();
                Assert.Equal(mode, reopened.Mode);
            }
            await prefs.SetAsync(null);
            using var disabled = await Open();
            Assert.Null(disabled.Mode);
            await File.WriteAllTextAsync(file, "2", TestContext.Current.CancellationToken);
            using var invalid = await Open();
            Assert.Null(invalid.Mode);
        }
        finally
        {
            foreach (var entry in directory.GetFiles()) entry.Delete();
            directory.Delete();
        }
    }
}

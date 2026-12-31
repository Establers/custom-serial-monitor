using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalPermissionSettingsTests
{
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
            var prefs = await Open();
            Assert.Null(prefs.Mode);
            foreach (var mode in Enum.GetValues<TerminalPermission>())
            {
                await prefs.SetAsync(mode);
                Assert.Equal(mode, (await Open()).Mode);
            }
            await prefs.SetAsync(null);
            Assert.Null((await Open()).Mode);
            await File.WriteAllTextAsync(file, "2", TestContext.Current.CancellationToken);
            Assert.Null((await Open()).Mode);
        }
        finally
        {
            foreach (var entry in directory.GetFiles()) entry.Delete();
            directory.Delete();
        }
    }
}

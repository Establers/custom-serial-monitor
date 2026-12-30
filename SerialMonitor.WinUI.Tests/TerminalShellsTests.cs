namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalShellsTests
{
    [Fact]
    public void DiscoveryIgnoresRelativePathsAndDoesNotMistakeWslForGitBash()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"..\tools\pwsh.exe", @"C:\Windows\System32\bash.exe",
            @"D:\My Tools\pwsh.exe", @"D:\My Git\cmd\git.exe", @"D:\My Git\bin\bash.exe"
        };
        const string path = @".;..\tools;C:\Windows\System32;""D:\My Tools"";D:\My Git\cmd\";
        Assert.Equal(@"D:\My Tools\pwsh.exe", LocalShell.FindOnPath(path, ShellKind.PowerShell, files.Contains));
        Assert.Equal(@"D:\My Git\bin\bash.exe", LocalShell.FindOnPath(path, ShellKind.GitBash, files.Contains));
        files.Remove(@"D:\My Git\cmd\git.exe");
        Assert.Null(LocalShell.FindOnPath(path, ShellKind.GitBash, files.Contains));
        Assert.Null(LocalShell.FindOnPath(@"relative;.;\\host\share;D:tools", ShellKind.PowerShell, _ => true));
    }

    [Fact]
    public async Task DefaultSurvivesReloadButCannotSupplyAnExecutableOrCommand()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("TerminalSettings");
        try
        {
            var catalog = new TerminalShells(directory.FullName);
            await catalog.LoadAsync();
            var shell = catalog.Items.Single(s => s.Kind == ShellKind.CommandPrompt);
            await catalog.SetDefaultAsync(shell, token);
            var saved = Assert.Single(directory.GetFiles());
            Assert.Equal("CommandPrompt", await File.ReadAllTextAsync(saved.FullName, token));
            var loaded = new TerminalShells(directory.FullName);
            await loaded.LoadAsync();
            Assert.Equal(shell, loaded.Default);
            await Assert.ThrowsAsync<ArgumentException>(() =>
                loaded.SetDefaultAsync(shell with { Arguments = "not a detected shell" }, token));
            await File.WriteAllTextAsync(saved.FullName, @"C:\unknown\app.exe", token);
            var fallback = new TerminalShells(directory.FullName);
            await fallback.LoadAsync();
            Assert.Equal(fallback.Items[0], fallback.Default);
        }
        finally
        {
            foreach (var file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }
}

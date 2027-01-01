using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ProjectNotesFolderTests : IDisposable
{
    private readonly DirectoryInfo _profile = Directory.CreateTempSubdirectory("ProjectNotes-");

    [Fact]
    public void GuideUsesTheWindowsSkillDirectoryAndShipsNoStarterFiles()
    {
        var guide = new PluginGuideViewModel();
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE")!, ".serial-monitor", "skills", "docs"),
            guide.ProjectNotesPath);
        Assert.DoesNotContain(typeof(ProjectNotesFolder).Assembly.GetManifestResourceNames(),
            name => name.StartsWith("SerialMonitor.AgentMemory.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpeningCreatesOnlyTheFolderAndNeverImportsOrOverwritesUserFiles()
    {
        var legacy = _profile.CreateSubdirectory(@"AppData\Local\SerialMonitor\Notes");
        var index = Path.Combine(legacy.FullName, "INDEX.md");
        var product = Path.Combine(legacy.CreateSubdirectory("products").FullName, "board.md");
        File.WriteAllText(index, "User index");
        File.WriteAllText(product, "Prior test evidence");

        var folder = new ProjectNotesFolder(_profile.FullName);
        Assert.Equal(Path.Combine(_profile.FullName, ".serial-monitor", "skills", "docs"), folder.DirectoryPath);
        Assert.False(Directory.Exists(folder.DirectoryPath));
        var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(folder.EnsureDirectory, TestContext.Current.CancellationToken)));
        Assert.All(paths, path => Assert.Equal(folder.DirectoryPath, path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.DirectoryPath));

        var note = Path.Combine(folder.DirectoryPath, "board-0123456789abcdef.md");
        File.WriteAllText(note, "Protocol and test notes");
        folder.EnsureDirectory();
        Assert.Equal([note], Directory.GetFileSystemEntries(folder.DirectoryPath));
        Assert.Equal("Protocol and test notes", File.ReadAllText(note));
        Assert.Equal("User index", File.ReadAllText(index));
        Assert.Equal("Prior test evidence", File.ReadAllText(product));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    public void MissingProfileNeverFallsBackToTheWorkingDirectory(string? path)
    {
        var folder = new ProjectNotesFolder(path);
        Assert.Empty(folder.DirectoryPath);
        Assert.Throws<DirectoryNotFoundException>(folder.EnsureDirectory);
    }

    [Fact]
    public void AnObstructionIsPreservedAndOpeningCanBeRetried()
    {
        var folder = new ProjectNotesFolder(_profile.FullName);
        var file = Path.Combine(_profile.FullName, ".serial-monitor");
        File.WriteAllText(file, "Keep me");
        Assert.ThrowsAny<IOException>(folder.EnsureDirectory);
        Assert.Equal("Keep me", File.ReadAllText(file));
        File.Delete(file);
        Assert.True(Directory.Exists(folder.EnsureDirectory()));
    }

    [Fact]
    public async Task DoesNotCreateChildrenThroughAJunction()
    {
        var target = _profile.CreateSubdirectory("other");
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        start.Environment["SM_LINK"] = Path.Combine(_profile.FullName, ".serial-monitor");
        start.Environment["SM_TARGET"] = target.FullName;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:SM_LINK -Target $env:SM_TARGET -ErrorAction Stop | Out-Null");
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);

        var folder = new ProjectNotesFolder(_profile.FullName);
        Assert.ThrowsAny<IOException>(folder.EnsureDirectory);
        Assert.Empty(target.EnumerateFileSystemInfos());
    }

    public void Dispose() => _profile.Delete(recursive: true);
}

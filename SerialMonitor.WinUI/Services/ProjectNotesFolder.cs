namespace SerialMonitor.WinUI.Services;

// The GUI opens the Windows folder only. The skill selects and maintains the project file.
internal sealed class ProjectNotesFolder(string? userProfile)
{
    private static readonly string[] Parts = [".serial-monitor", "skills", "docs"];
    public string DirectoryPath { get; } = string.IsNullOrWhiteSpace(userProfile) || !Path.IsPathFullyQualified(userProfile)
        ? string.Empty : Path.Combine(userProfile, Path.Combine(Parts));

    public string EnsureDirectory()
    {
        if (DirectoryPath.Length == 0) throw new DirectoryNotFoundException("Missing Windows user profile.");
        var current = new DirectoryInfo(userProfile!);
        CheckDirectory(current);
        foreach (var part in Parts)
        {
            // Check each component before creating anything underneath it.
            current = Directory.CreateDirectory(Path.Combine(current.FullName, part));
            CheckDirectory(current);
        }
        return DirectoryPath;
    }

    private static void CheckDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Project notes require a local directory without links.");
    }
}

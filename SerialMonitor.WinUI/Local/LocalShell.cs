using Microsoft.Win32;

namespace SerialMonitor.WinUI;

internal sealed record LocalShell(string Name, string Executable, string Arguments)
{
    // Use known installation paths. The working folder never participates in resolving a shell.
    internal static IReadOnlyList<LocalShell> Installed()
    {
        var shells = new List<LocalShell>();
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system = Environment.SystemDirectory;
        void Add(string name, string path, string args = "")
        {
            if (Path.IsPathFullyQualified(path) && File.Exists(path))
                shells.Add(new(name, path, args));
        }

        Add("PowerShell 7", Path.Combine(programs, @"PowerShell\7\pwsh.exe"), "-NoLogo");
        Add("Windows PowerShell", Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo");
        Add("CMD", Path.Combine(system, "cmd.exe"));
        Add("Git Bash", Path.Combine(programs, @"Git\bin\bash.exe"), "-i");
        if (HasDefaultDistribution())
            Add("WSL", Path.Combine(system, "wsl.exe"));
        return shells;
    }

    private static bool HasDefaultDistribution()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Lxss",
                "DefaultDistribution", null) is string { Length: > 0 };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

internal sealed record LocalProfile(LocalShell Shell, string Directory, string Name = "")
{
    internal string WorkingDirectory => Directory.Length == 0
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : Directory;
    internal string Caption => Name.Length == 0 ? Shell.Name : Name;
}

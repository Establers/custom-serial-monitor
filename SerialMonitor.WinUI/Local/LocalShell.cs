using Microsoft.Win32;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal enum ShellKind { PowerShell, WindowsPowerShell, CommandPrompt, GitBash, Wsl }

internal sealed record LocalShell(ShellKind Kind, string Executable, string Arguments)
{
    public string Name => Kind switch
    {
        ShellKind.PowerShell => "PowerShell 7",
        ShellKind.WindowsPowerShell => "Windows PowerShell",
        ShellKind.CommandPrompt => UiText.Get("TerminalCommandPrompt", "Command Prompt"),
        ShellKind.GitBash => "Git Bash",
        ShellKind.Wsl => "WSL",
        _ => throw new ArgumentOutOfRangeException()
    };

    // Called on a worker. Prefer the normal installation over PATH shims bundled with other apps.
    internal static IReadOnlyList<LocalShell> Installed()
    {
        var shells = new List<LocalShell>();
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system = Environment.SystemDirectory;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        void Add(ShellKind kind, string? path, string args = "")
        {
            if (path is not null && Path.IsPathFullyQualified(path) && File.Exists(path))
                shells.Add(new(kind, path, args));
        }

        var powerShell = FirstExisting(PowerShellLocations(programs)) ?? FindOnPath(path, ShellKind.PowerShell, File.Exists);
        var bash = FirstExisting(GitLocations(programs, local)) ?? FindOnPath(path, ShellKind.GitBash, File.Exists);
        Add(ShellKind.PowerShell, powerShell, "-NoLogo");
        Add(ShellKind.WindowsPowerShell, Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo");
        Add(ShellKind.CommandPrompt, Path.Combine(system, "cmd.exe"));
        Add(ShellKind.GitBash, bash, "-i");
        if (ReadValue(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Lxss",
            "DefaultDistribution") is { Length: > 0 })
            Add(ShellKind.Wsl, Path.Combine(system, "wsl.exe"));
        return shells;
    }

    private static IEnumerable<string> PowerShellLocations(string programs)
    {
        yield return Path.Combine(programs, @"PowerShell\7\pwsh.exe");
        const string versions = @"SOFTWARE\Microsoft\PowerShellCore\InstalledVersions";
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            string[] names;
            try
            {
                using var key = root.OpenSubKey(versions);
                names = key?.GetSubKeyNames() ?? [];
            }
            catch (Exception ex) when (RegistryUnavailable(ex)) { continue; }
            foreach (var name in names)
                if (ReadValue(root, versions + @"\" + name, "InstallLocation") is { Length: > 0 } folder)
                    yield return Path.Combine(folder, "pwsh.exe");
        }
    }

    private static IEnumerable<string> GitLocations(string programs, string local)
    {
        yield return Path.Combine(programs, @"Git\bin\bash.exe");
        yield return Path.Combine(local, @"Programs\Git\bin\bash.exe");
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            if (ReadValue(root, @"SOFTWARE\GitForWindows", "InstallPath") is { Length: > 0 } folder)
                yield return Path.Combine(folder, @"bin\bash.exe");
    }

    private static string? ReadValue(RegistryKey root, string path, string name)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception ex) when (RegistryUnavailable(ex)) { return null; }
    }

    private static bool RegistryUnavailable(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or System.Security.SecurityException;

    private static bool LocalPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && Path.IsPathFullyQualified(path);

    private static string? FirstExisting(IEnumerable<string> paths) =>
        paths.FirstOrDefault(candidate => LocalPath(candidate) && File.Exists(candidate));

    internal static string? FindOnPath(string path, ShellKind kind, Func<string, bool> exists)
    {
        foreach (var entry in path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = Path.TrimEndingDirectorySeparator(entry.Trim('"'));
            if (!LocalPath(folder)) continue;
            if (kind == ShellKind.PowerShell)
            {
                var file = Path.Combine(folder, "pwsh.exe");
                if (exists(file)) return file;
            }
            // Windows also ships a bash.exe launcher for WSL. Only accept Git's own directory layout.
            if (kind != ShellKind.GitBash || !exists(Path.Combine(folder, "git.exe"))) continue;
            var root = Path.GetDirectoryName(folder);
            if (root is null) continue;
            var bash = Path.Combine(root, @"bin\bash.exe");
            if (exists(bash) && exists(Path.Combine(root, @"cmd\git.exe"))) return bash;
        }
        return null;
    }
}

internal sealed record LocalProfile(LocalShell Shell, string Directory, string Name = "")
{
    internal string WorkingDirectory => string.IsNullOrWhiteSpace(Directory) ? AppContext.BaseDirectory : Directory;
    internal string Caption => string.IsNullOrWhiteSpace(Name) ? Shell.Name : Name;
}

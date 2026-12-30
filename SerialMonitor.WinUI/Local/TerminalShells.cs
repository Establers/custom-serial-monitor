using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

// Per window. Persist only a shell identifier, never an executable, command line or working folder.
internal sealed class TerminalShells(string profileDirectory)
{
    private readonly string _path = Path.Combine(profileDirectory, "terminal-shell.txt");
    private readonly SemaphoreSlim _save = new(1, 1);
    private Task? _load;
    internal IReadOnlyList<LocalShell> Items { get; private set; } = Array.Empty<LocalShell>();
    internal LocalShell? Default { get; private set; }

    internal Task LoadAsync() => _load ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        var (items, saved) = await Task.Run(() => (LocalShell.Installed(), ReadDefault()));
        Items = items;
        Default = items.FirstOrDefault(s => s.Kind.ToString() == saved) ?? items.FirstOrDefault();
    }

    private string? ReadDefault()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 64) return null;
            using var reader = new StreamReader(file);
            return reader.ReadToEnd().Trim();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RuntimeDiagnostics.RecordError("Terminal.LoadDefault", ex);
            return null;
        }
    }

    internal async Task SetDefaultAsync(LocalShell shell, CancellationToken token)
    {
        await LoadAsync().WaitAsync(token);
        if (!Items.Contains(shell)) throw new ArgumentException(nameof(shell));
        await _save.WaitAsync(token);
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(profileDirectory);
                var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, shell.Kind.ToString());
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, _path, overwrite: true);
                }
                finally { File.Delete(temporary); }
            }, token);
            Default = shell;
        }
        finally { _save.Release(); }
    }
}

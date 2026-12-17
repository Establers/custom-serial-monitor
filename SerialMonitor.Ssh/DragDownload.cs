namespace SerialMonitor.Ssh;

// Only a completed file is handed to Explorer. The folder is private to a
// single drag and is not a user-selected download destination.
public sealed class DragDownload
{
    private readonly string _root;
    public string Folder { get; }
    public string FilePath { get; }

    public DragDownload(string root, string name)
    {
        if (!SftpService.IsLocalName(name)) throw new ArgumentException(nameof(name));
        _root = root;
        Folder = Path.Combine(root, "drop-" + Guid.NewGuid().ToString("N"));
        FilePath = Path.Combine(Folder, name);
        Directory.CreateDirectory(Folder);
        CleanupAbandoned();
    }

    private void CleanupAbandoned()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_root, "drop-*"))
            {
                if (dir == Folder || !Guid.TryParseExact(Path.GetFileName(dir)[5..], "N", out _) ||
                    Directory.GetLastWriteTimeUtc(dir) >= DateTime.UtcNow.AddDays(-1)) continue;
                Remove(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Remove(string directory)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Release() => Remove(Folder);
}

namespace SerialMonitor.Ssh;

// Only a completed file is handed to Explorer. The folder is private to a
// single drag and is not a user-selected download destination.
public sealed class DragDownload
{
    private readonly string _root;
    private FileStream? _lease;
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

    public static async Task<DragDownload> PrepareAsync(SftpService files, RemoteEntry entry,
        Action<TransferProgress> progress, CancellationToken token)
    {
        var copy = new DragDownload(Path.Combine(Path.GetTempPath(), "SerialMonitor.Sftp"), entry.Name);
        try
        {
            // The length offered to Explorer must still match after verification.
            if (!await files.DownloadAsync(entry, copy.Folder, _ => Task.FromResult(false), progress, token).ConfigureAwait(false)
                || new FileInfo(copy.FilePath).Length != entry.Length)
                throw new IOException("Remote file changed. Refresh the file list.");
            token.ThrowIfCancellationRequested();
            // Allow shell readers, but keep the abandoned-folder sweep in
            // another window or process from deleting an active Windows copy.
            copy._lease = File.OpenRead(copy.FilePath);
            return copy;
        }
        catch { copy.Release(); throw; }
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

    private static bool Remove(string directory)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
            return true;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return !Directory.Exists(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Release()
    {
        _lease?.Dispose();
        Remove(Folder);
    }

    // Explorer may report completion just before closing its last handle.
    // Retry off the UI thread, leaving persistent locks for the next sweep.
    public Task<bool> ReleaseAsync() => Task.Run(async () =>
    {
        _lease?.Dispose();
        for (var delay = 100; delay <= 1600; delay *= 2)
        {
            if (Remove(Folder)) return true;
            await Task.Delay(delay).ConfigureAwait(false);
        }
        return Remove(Folder);
    });
}

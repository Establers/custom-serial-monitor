using System.Diagnostics;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace SerialMonitor.Ssh;

public sealed partial class SshSession
{
    // A file request cannot block the PTY socket or ask the user to approve
    // a second, different host key. Only one browser is opened per session.
    public async Task<SftpService> OpenFilesAsync(CancellationToken token)
    {
        var client = new SftpClient(Connection(_profile, _auth))
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15), OperationTimeout = TimeSpan.FromSeconds(20)
        };
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            e.CanTrust = Fingerprint(e) == _fingerprint;
        };
        try
        {
            await client.ConnectAsync(token).ConfigureAwait(false);
            return new SftpService(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

public sealed record RemoteEntry(string Name, string Path, bool Directory, bool File, long Length);
public sealed record RemoteFolder(string Path, IReadOnlyList<RemoteEntry> Entries);
public readonly record struct TransferProgress(long Bytes, long Length, double BytesPerSecond);

public sealed class SftpService : IDisposable
{
    private readonly SftpClient _client;
    internal SftpService(SftpClient client) => _client = client;
    public bool Connected => _client.IsConnected;
    public void Dispose() => _client.Dispose();

    public static string Child(string folder, string name)
    {
        if (!folder.StartsWith('/') || string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.Contains('/') || name.Any(char.IsControl))
            throw new ArgumentException("Invalid remote path.");
        return folder.TrimEnd('/') + "/" + name;
    }

    // Never let a remote name introduce a path, alternate data stream,
    // device alias or a trailing dot/space normalized away by Windows.
    public static bool IsLocalName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name[^1] is '.' or ' ' ||
            name.Any(char.IsControl) || name.IndexOfAny("<>:\"/\\|?*".ToCharArray()) >= 0) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "AUX" or "NUL" or "PRN" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }

    public async Task<RemoteFolder> ListAsync(string? directory, CancellationToken token)
    {
        if (directory is not null) await _client.ChangeDirectoryAsync(directory, token).ConfigureAwait(false);
        var folder = _client.WorkingDirectory;
        var entries = new List<RemoteEntry>();
        await foreach (var entry in EntriesAsync(folder, token).ConfigureAwait(false))
        {
            if (entries.Count == 10000) throw new IOException("Directory exceeds the 10,000 entry display limit.");
            entries.Add(new(entry.Name, entry.FullName, entry.IsDirectory, entry.IsRegularFile, entry.Length));
        }
        return new(folder, entries.OrderByDescending(e => e.Directory).ThenBy(e => e.Name, StringComparer.Ordinal).ToArray());
    }

    private async IAsyncEnumerable<ISftpFile> EntriesAsync(string folder,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in _client.ListDirectoryAsync(folder, token).ConfigureAwait(false))
        {
            if (item.Name is "." or ".." || item.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.Name)) continue;
            if (item.FullName != Child(folder, item.Name)) throw new InvalidDataException("Unexpected directory entry.");
            yield return item;
        }
    }

    // Use the actual directory entry for delete and rename. A canonical
    // path lookup on the final component can follow a symbolic link.
    private async Task<ISftpFile?> FindAsync(string path, CancellationToken token)
    {
        var slash = path.LastIndexOf('/');
        var parent = slash == 0 ? "/" : path[..slash];
        if (Child(parent, path[(slash + 1)..]) != path) throw new ArgumentException(nameof(path));
        await foreach (var file in EntriesAsync(parent, token).ConfigureAwait(false))
            if (file.FullName == path) return file;
        return null;
    }

    public async Task DeleteAsync(RemoteEntry entry, CancellationToken token)
    {
        var file = await FindAsync(entry.Path, token).ConfigureAwait(false) ?? throw new FileNotFoundException(entry.Path);
        await file.DeleteAsync(token).ConfigureAwait(false); // Nonrecursive, including for folders.
    }

    public async Task RenameAsync(RemoteEntry entry, string name, CancellationToken token)
    {
        var target = Child(entry.Path[..(entry.Path.LastIndexOf('/') + 1)], name);
        if (await FindAsync(target, token).ConfigureAwait(false) is not null) throw new IOException("Destination already exists.");
        var file = await FindAsync(entry.Path, token).ConfigureAwait(false) ?? throw new FileNotFoundException(entry.Path);
        token.ThrowIfCancellationRequested();
        file.MoveTo(target);
    }

    public async Task<bool> UploadAsync(string source, string directory, Func<string, Task<bool>> overwrite,
        Action<TransferProgress> progress, CancellationToken token)
    {
        var target = Child(directory, Path.GetFileName(source));
        var original = await FindAsync(target, token).ConfigureAwait(false);
        if (original is { IsRegularFile: false }) throw new IOException("Destination is not a regular file.");
        // Capture the version being confirmed, including edits made while the
        // prompt is open. If it cannot be read, it cannot be safely replaced.
        byte[]? originalDigest = null;
        if (original is not null)
        {
            originalDigest = await RemoteDigestAsync(original, token).ConfigureAwait(false);
            await CheckMetadataAsync(original, token).ConfigureAwait(false);
            if (!await overwrite(target).ConfigureAwait(false)) return false;
        }

        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var pending = Child(directory, $".sm-{Guid.NewGuid():N}.part");
        var owned = false;
        try
        {
            await using (var output = await _client.OpenAsync(pending, FileMode.CreateNew, FileAccess.Write, token).ConfigureAwait(false))
            {
                owned = true;
                _client.ChangePermissions(pending, 600);
                await CopyAsync(input, output, input.Length, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (original is not null)
            {
                await VerifyRemoteAsync(original, originalDigest!, token).ConfigureAwait(false);
                _client.ChangePermissions(pending, Permissions(original));
                await CheckMetadataAsync(original, token).ConfigureAwait(false);
            }
            // SFTP v3 rename must not overwrite. For a confirmed replacement
            // require POSIX rename; never delete the original as a fallback.
            token.ThrowIfCancellationRequested();
            _client.RenameFile(pending, target, isPosix: original is not null);
            owned = false;
            return true;
        }
        finally
        {
            if (owned)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _client.DeleteFileAsync(pending, cleanup.Token).ConfigureAwait(false); }
                catch (Exception) when (!Connected || token.IsCancellationRequested) { }
            }
        }
    }

    private static short Permissions(ISftpFile file)
    {
        static int Bits(bool r, bool w, bool x) => (r ? 4 : 0) | (w ? 2 : 0) | (x ? 1 : 0);
        return (short)(100 * Bits(file.OwnerCanRead, file.OwnerCanWrite, file.OwnerCanExecute) +
            10 * Bits(file.GroupCanRead, file.GroupCanWrite, file.GroupCanExecute) +
            Bits(file.OthersCanRead, file.OthersCanWrite, file.OthersCanExecute));
    }

    public async Task<bool> DownloadAsync(RemoteEntry entry, string directory, Func<string, Task<bool>> overwrite,
        Action<TransferProgress> progress, CancellationToken token)
    {
        if (!IsLocalName(entry.Name) || !entry.File) throw new ArgumentException("Invalid Windows file name or type.");
        var target = Path.Combine(directory, entry.Name);
        var original = new FileInfo(target);
        var replace = original.Exists;
        if (replace)
        {
            if (original.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Cannot replace a link or reparse point.");
            if (!await overwrite(target).ConfigureAwait(false)) return false;
        }
        var file = await FindAsync(entry.Path, token).ConfigureAwait(false);
        if (file is not { IsRegularFile: true }) throw new IOException("Source is not a regular file.");
        var pending = Path.Combine(directory, $".sm-{Guid.NewGuid():N}.part");
        var owned = false;
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await _client.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false))
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                owned = true;
                await CopyAsync(input, output, file.Length, progress, token, digest).ConfigureAwait(false);
            }
            await VerifyRemoteAsync(file, digest.GetHashAndReset(), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (replace)
            {
                // FileInfo retains the metadata from before the confirmation.
                // Do not overwrite a newer local edit made during the transfer.
                var current = new FileInfo(target);
                if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    current.Length != original.Length || current.LastWriteTimeUtc != original.LastWriteTimeUtc)
                    throw new IOException("Destination changed during download.");
            }
            File.Move(pending, target, replace);
            owned = false;
            return true;
        }
        finally { if (owned) File.Delete(pending); }
    }

    private async Task CheckMetadataAsync(ISftpFile expected, CancellationToken token)
    {
        var current = await FindAsync(expected.FullName, token).ConfigureAwait(false);
        if (current is not { IsRegularFile: true } || current.Length != expected.Length ||
            current.LastWriteTimeUtc != expected.LastWriteTimeUtc ||
            current.UserId != expected.UserId || current.GroupId != expected.GroupId ||
            Permissions(current) != Permissions(expected) ||
            current.Attributes.IsUIDBitSet != expected.Attributes.IsUIDBitSet ||
            current.Attributes.IsGroupIDBitSet != expected.Attributes.IsGroupIDBitSet ||
            current.Attributes.IsStickyBitSet != expected.Attributes.IsStickyBitSet)
            throw new IOException("Remote file changed during transfer.");
    }

    private async Task<byte[]> RemoteDigestAsync(ISftpFile file, CancellationToken token)
    {
        await using var input = await _client.OpenAsync(file.FullName, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await CopyAsync(input, Stream.Null, file.Length, null, token, digest).ConfigureAwait(false);
        return digest.GetHashAndReset();
    }

    private async Task VerifyRemoteAsync(ISftpFile file, byte[] expected, CancellationToken token)
    {
        // SFTP v3 timestamps have one-second resolution. Reopen the path so a
        // same-size rewrite or replacement cannot silently mix two versions.
        await CheckMetadataAsync(file, token).ConfigureAwait(false);
        var current = await RemoteDigestAsync(file, token).ConfigureAwait(false);
        if (!current.AsSpan().SequenceEqual(expected))
            throw new IOException("Remote file contents changed during transfer.");
        await CheckMetadataAsync(file, token).ConfigureAwait(false);
    }

    private static async Task CopyAsync(Stream input, Stream output, long length, Action<TransferProgress>? progress,
        CancellationToken token, IncrementalHash? digest = null)
    {
        var clock = Stopwatch.StartNew();
        var buffer = new byte[65536];
        long total = 0, next = 0;
        while (true)
        {
            var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) break;
            total += count;
            if (total > length) throw new IOException("Source grew during transfer.");
            digest?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (progress is not null && clock.ElapsedMilliseconds >= next)
            {
                progress(new(total, length, total / Math.Max(clock.Elapsed.TotalSeconds, .001)));
                next = clock.ElapsedMilliseconds + 100;
            }
            token.ThrowIfCancellationRequested();
        }
        if (total != length) throw new EndOfStreamException("Source ended during transfer.");
        await output.FlushAsync(token).ConfigureAwait(false);
        progress?.Invoke(new(total, length, total / Math.Max(clock.Elapsed.TotalSeconds, .001)));
    }
}

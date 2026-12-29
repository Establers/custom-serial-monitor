using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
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

public sealed record RemoteEntry(string Name, string Path, bool Directory, bool File, long Length)
{
    public DateTime ModifiedUtc { get; init; }
    public string? Mode { get; init; }
}
public sealed record RemoteFolder(string Path, IReadOnlyList<RemoteEntry> Entries);

public sealed partial class SftpService : IDisposable
{
    private readonly SftpClient _client;
    private string? _listedDirectory;
    private readonly Lock _closeGate = new();
    private volatile Task _pendingReadClose = Task.CompletedTask;
    internal SftpService(SftpClient client) => _client = client;
    public bool Connected => _client.IsConnected && _pendingReadClose.IsCompleted;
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

    public Task<RemoteFolder> ListAsync(string? directory, CancellationToken token) =>
        ListAsync(directory, null, token);

    public async Task<RemoteFolder> ListAsync(string? directory, string? displayedDirectory, CancellationToken token)
    {
        // Never change the client's working directory during a tentative read.
        // The panel can retain its last listing across an SFTP reconnect.
        var folder = displayedDirectory ?? _listedDirectory ?? _client.WorkingDirectory;
        if (!string.IsNullOrEmpty(directory))
        {
            var path = directory.StartsWith('/') ? directory : folder.TrimEnd('/') + "/" + directory;
            // Let the server resolve ".." and links using remote path semantics.
            var target = await _client.GetAsync(path, token).ConfigureAwait(false);
            if (!target.IsDirectory) throw new DirectoryNotFoundException(path);
            folder = target.FullName;
        }
        if (!folder.StartsWith('/')) throw new InvalidDataException("Unexpected remote directory.");
        var entries = new List<RemoteEntry>();
        await foreach (var entry in EntriesAsync(folder, strict: false, token).ConfigureAwait(false))
        {
            if (entries.Count == 10000) throw new IOException("Directory exceeds the 10,000 entry display limit.");
            entries.Add(Describe(entry));
        }
        var sorted = entries.OrderByDescending(e => e.Directory).ThenBy(e => e.Name, StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
        _listedDirectory = folder;
        return new(folder, sorted);
    }

    private async IAsyncEnumerable<ISftpFile> EntriesAsync(string folder, bool strict,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in _client.ListDirectoryAsync(folder, token).ConfigureAwait(false))
        {
            if (item.Name is "." or "..") continue;
            if (item.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.Name))
            {
                // A listing can omit unusable names. A recursive operation
                // must not silently report an incomplete tree as successful.
                if (strict) throw new IOException($"Unsupported remote name in {folder}");
                continue;
            }
            if (item.FullName != Child(folder, item.Name)) throw new InvalidDataException("Unexpected directory entry.");
            yield return item;
        }
    }

    private static string ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        if (slash < 0) throw new ArgumentException(nameof(path));
        var parent = slash == 0 ? "/" : path[..slash];
        if (Child(parent, path[(slash + 1)..]) != path) throw new ArgumentException(nameof(path));
        return parent;
    }

    // Use the actual directory entry for delete and rename. A canonical
    // path lookup on the final component can follow a symbolic link.
    private async Task<ISftpFile?> FindAsync(string path, CancellationToken token)
    {
        var parent = ParentOf(path);
        await foreach (var file in EntriesAsync(parent, strict: false, token).ConfigureAwait(false))
            if (file.FullName == path) return file;
        return null;
    }

    // Recheck one known file without paging through its directory on each pass.
    // SSH.NET canonicalizes before LSTAT. Reject both redirects and links
    // returned by servers that leave the final component unresolved.
    private async Task<ISftpFile> ReadRegularFileAsync(string path, CancellationToken token)
    {
        ParentOf(path);
        try
        {
            var file = await _client.GetAsync(path, token).ConfigureAwait(false);
            if (file.FullName != path || !file.IsRegularFile)
                throw new IOException("Remote file changed or is not a regular file.");
            return file;
        }
        catch (SftpPathNotFoundException ex) { throw new FileNotFoundException("Remote file not found.", path, ex); }
    }

    public async Task DeleteAsync(RemoteEntry entry, CancellationToken token)
    {
        var file = await FindAsync(entry.Path, token).ConfigureAwait(false) ?? throw new FileNotFoundException(entry.Path);
        await file.DeleteAsync(token).ConfigureAwait(false); // Nonrecursive, including for folders.
    }

    public async Task RenameAsync(RemoteEntry entry, string name, CancellationToken token)
    {
        var parent = ParentOf(entry.Path);
        var target = Child(parent, name);
        await CheckDirectoryAsync(parent, token).ConfigureAwait(false);
        if (await FindAsync(target, token).ConfigureAwait(false) is not null) throw new IOException("Destination already exists.");
        var file = await FindAsync(entry.Path, token).ConfigureAwait(false) ?? throw new FileNotFoundException(entry.Path);
        CheckSelection(entry, file);
        token.ThrowIfCancellationRequested();
        file.MoveTo(target);
    }

    public async Task<bool> UploadAsync(string source, string directory, Func<string, Task<bool>> overwrite,
        Action<TransferProgress> progress, CancellationToken token)
    {
        var target = Child(directory, Path.GetFileName(source));
        var original = await FindAsync(target, token).ConfigureAwait(false);
        return await UploadKnownAsync(source, directory, original, overwrite, progress, token).ConfigureAwait(false);
    }

    private async Task<bool> UploadKnownAsync(string source, string directory, ISftpFile? original,
        Func<string, Task<bool>> overwrite, Action<TransferProgress> progress, CancellationToken token,
        TransferFile? planned = null)
    {
        var target = Child(directory, Path.GetFileName(source));
        if (original is { IsRegularFile: false } or { IsSymbolicLink: true }) throw new IOException("Destination is not a regular file.");
        // Capture the version being confirmed, including edits made while the
        // prompt is open. If it cannot be read, it cannot be safely replaced.
        byte[]? originalDigest = null;
        if (original is not null)
        {
            originalDigest = await RemoteDigestAsync(original, TransferStage.CheckingDestination, progress, token).ConfigureAwait(false);
            await CheckMetadataAsync(original, token).ConfigureAwait(false);
            if (!await overwrite(target).ConfigureAwait(false)) return false;
        }

        token.ThrowIfCancellationRequested();
        if (planned is { } file)
        {
            // A queued file may wait through other transfers and user prompts.
            // Reject redirected directories on either side before opening it.
            await CheckDirectoryAsync(directory, token).ConfigureAwait(false);
            var current = new FileInfo(source);
            var parent = current.Directory;
            for (var level = 0; level < file.Depth; level++)
            {
                if (parent is null || !parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Local directory changed before upload: {source}");
                parent = parent.Parent;
            }
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                current.Length != file.Length || current.LastWriteTimeUtc != file.ModifiedUtc)
                throw new IOException($"Local file changed before upload: {source}");
        }
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            planned is { Length: <= 65536 } ? 1 : 65536, true);
        await PublishAsync(input, directory, target, original, originalDigest, progress, token).ConfigureAwait(false);
        return true;
    }

    private async Task<SftpFileStream> OpenPendingWriteAsync(string path, CancellationToken token)
    {
        // Once OPEN has been sent the server may already have created the file. Give
        // its reply a bounded grace period on cancellation so we can close the
        // handle and remove only a file whose exclusive creation was confirmed.
        token.ThrowIfCancellationRequested();
        using var opening = new CancellationTokenSource(_client.OperationTimeout);
        using var registration = token.Register(() => opening.CancelAfter(TimeSpan.FromSeconds(3)));
        try
        {
            return await _client.OpenAsync(path, FileMode.CreateNew, FileAccess.Write, opening.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out creating the remote temporary file.", ex);
        }
    }

    private async Task PublishAsync(Stream input, string directory, string target, ISftpFile? original,
        byte[]? originalDigest, Action<TransferProgress> progress, CancellationToken token, byte[]? verifyOutput = null)
    {
        var length = input.Length;
        var pending = Child(directory, $".sm-{Guid.NewGuid():N}.part");
        var owned = false;
        var editorRenameStarted = false;
        try
        {
            await using (var output = await OpenPendingWriteAsync(pending, token).ConfigureAwait(false))
            {
                owned = true;
                token.ThrowIfCancellationRequested();
                _client.ChangePermissions(pending, 600);
                await TransferStream.CopyAsync(input, output, length, progress, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (verifyOutput is not null)
            {
                var staged = await ReadRegularFileAsync(pending, token).ConfigureAwait(false);
                await VerifyRemoteAsync(staged, verifyOutput, progress, token).ConfigureAwait(false);
                if (original is not null && (staged.UserId != original.UserId || staged.GroupId != original.GroupId))
                    throw new IOException("Cannot preserve the owner and group of the remote file.");
            }
            if (original is not null)
            {
                await VerifyRemoteAsync(original, originalDigest!, progress, token).ConfigureAwait(false);
                _client.ChangePermissions(pending, Permissions(original));
                if (verifyOutput is not null && ReadMode(await ReadRegularFileAsync(pending, token).ConfigureAwait(false)) != ReadMode(original))
                    throw new IOException("Cannot preserve the remote permissions.");
            }
            progress(new(0, 0, 0, TransferStage.Saving));
            if (original is not null) await CheckMetadataAsync(original, token).ConfigureAwait(false);
            // SFTP v3 rename must not overwrite. For a confirmed replacement
            // require POSIX rename; never delete the original as a fallback.
            token.ThrowIfCancellationRequested();
            editorRenameStarted = verifyOutput is not null;
            _client.RenameFile(pending, target, isPosix: original is not null);
            owned = false;
            progress(new(length, length, 0, TransferStage.Completed));
        }
        catch (Exception ex) when (editorRenameStarted)
        {
            // A lost reply may mean the server already replaced the file.
            throw new RemoteSaveUnconfirmedException(ex);
        }
        finally
        {
            if (owned)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _client.DeleteFileAsync(pending, cleanup.Token).ConfigureAwait(false); }
                catch (Exception) when (editorRenameStarted || !Connected || token.IsCancellationRequested) { }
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

    private static string ReadMode(ISftpFile file)
    {
        var attributes = file.Attributes;
        var special = (attributes.IsUIDBitSet ? 4 : 0) | (attributes.IsGroupIDBitSet ? 2 : 0) |
            (attributes.IsStickyBitSet ? 1 : 0);
        return (1000 * special + Permissions(file)).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static bool IsPermissionMode(string? text) =>
        text is { Length: 3 } && text.All(c => c is >= '0' and <= '7');

    public async Task ChangePermissionsAsync(RemoteEntry entry, string mode, CancellationToken token)
    {
        if (!IsPermissionMode(mode)) throw new ArgumentException("Expected three octal digits.", nameof(mode));
        if (!(entry.File || entry.Directory) || !IsPermissionMode(entry.Mode))
            throw new IOException("Cannot change permissions on links, special files or items with special mode bits.");

        await CheckDirectoryAsync(ParentOf(entry.Path), token).ConfigureAwait(false);
        var item = await _client.GetAsync(entry.Path, token).ConfigureAwait(false);
        CheckSelection(entry, item);
        token.ThrowIfCancellationRequested();
        if (mode == entry.Mode) return;
        // SSH.NET accepts the printed digits (e.g. 755), not the bit mask (493).
        _client.ChangePermissions(entry.Path, short.Parse(mode, System.Globalization.CultureInfo.InvariantCulture));
        var updated = await _client.GetAsync(entry.Path, token).ConfigureAwait(false);
        if (Describe(updated) != (entry with { Mode = mode }))
            throw new IOException($"Could not verify the new permissions. Refresh and check: {entry.Path}");
    }

    public async Task<bool> DownloadAsync(RemoteEntry entry, string directory, Func<string, Task<bool>> overwrite,
        Action<TransferProgress> progress, CancellationToken token)
    {
        if (!IsLocalName(entry.Name) || !entry.File) throw new ArgumentException("Invalid Windows file name or type.");
        return await DownloadFileAsync(new(entry.Path, entry.Name, directory, entry.Length),
            overwrite, progress, token, checkSnapshot: false).ConfigureAwait(false);
    }

    private async Task<bool> DownloadFileAsync(TransferFile item, Func<string, Task<bool>> overwrite,
        Action<TransferProgress> progress, CancellationToken token, bool checkSnapshot)
    {
        var destination = await DownloadDestination.ConfirmAsync(Path.Combine(item.Directory, item.Name),
            overwrite, token, progress, item.Depth).ConfigureAwait(false);
        if (destination is null) return false;
        var file = await ReadRegularFileAsync(item.Source, token).ConfigureAwait(false);
        // A later version would invalidate both the selected contents and the batch total.
        if (checkSnapshot && (file.Length != item.Length ||
            (item.ModifiedUtc != default && file.LastWriteTimeUtc != item.ModifiedUtc)))
            throw new IOException($"Remote file changed before download: {item.Source}");
        var pending = Path.Combine(item.Directory, $".sm-{Guid.NewGuid():N}.part");
        var owned = false;
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var input = await OpenReadAsync(item.Source, token).ConfigureAwait(false);
            try
            {
                destination.CheckDirectory();
                await using var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    file.Length <= 65536 ? 1 : 65536, true);
                owned = true;
                await TransferStream.CopyAsync(input, output, file.Length, progress, token, digest).ConfigureAwait(false);
            }
            finally { await CloseReadAsync(input, token).ConfigureAwait(false); }
            await VerifyRemoteAsync(file, digest.GetHashAndReset(), progress, token).ConfigureAwait(false);
            await destination.PublishAsync(pending, token, progress).ConfigureAwait(false);
            owned = false;
            progress(new(file.Length, file.Length, 0, TransferStage.Completed));
            return true;
        }
        finally
        {
            if (owned)
            {
                destination.CheckDirectory();
                File.Delete(pending);
            }
        }
    }

    private async Task CheckMetadataAsync(ISftpFile expected, CancellationToken token)
    {
        var current = await ReadRegularFileAsync(expected.FullName, token).ConfigureAwait(false);
        if (current.Length != expected.Length ||
            current.LastWriteTimeUtc != expected.LastWriteTimeUtc ||
            current.UserId != expected.UserId || current.GroupId != expected.GroupId ||
            Permissions(current) != Permissions(expected) ||
            current.Attributes.IsUIDBitSet != expected.Attributes.IsUIDBitSet ||
            current.Attributes.IsGroupIDBitSet != expected.Attributes.IsGroupIDBitSet ||
            current.Attributes.IsStickyBitSet != expected.Attributes.IsStickyBitSet)
            throw new IOException("Remote file changed during transfer.");
    }

    private async Task<SftpFileStream> OpenReadAsync(string path, CancellationToken token)
    {
        // The browser reconnects if this channel is still draining. A direct
        // caller reusing the service must not pile up unfinished CLOSE requests.
        await _pendingReadClose.WaitAsync(token).ConfigureAwait(false);
        return await _client.OpenAsync(path, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
    }

    private async Task CloseReadAsync(SftpFileStream input, CancellationToken token)
    {
        // SSH.NET has no cancellation token for CLOSE. Only a cancelled reader
        // may stop waiting for its reply. Writes and successful reads must
        // propagate close failures before a file can be published.
        var close = input.DisposeAsync().AsTask();
        try { await close.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A cancelled batch can have several CLOSE replies outstanding.
            lock (_closeGate)
                _pendingReadClose = Task.WhenAll(_pendingReadClose, ObserveCancelledCloseAsync(close));
            throw;
        }
    }

    private static async Task ObserveCancelledCloseAsync(Task close)
    {
        // The server may reply after cancellation or the browser may disconnect.
        await close.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<byte[]> RemoteDigestAsync(ISftpFile file, TransferStage stage, Action<TransferProgress> progress,
        CancellationToken token)
    {
        var input = await OpenReadAsync(file.FullName, token).ConfigureAwait(false);
        try { return await TransferStream.DigestAsync(input, file.Length, stage, progress, token).ConfigureAwait(false); }
        finally { await CloseReadAsync(input, token).ConfigureAwait(false); }
    }

    private async Task VerifyRemoteAsync(ISftpFile file, byte[] expected, Action<TransferProgress> progress,
        CancellationToken token)
    {
        // SFTP v3 timestamps have one-second resolution. Reopen the path so a
        // same-size rewrite or replacement cannot silently mix two versions.
        await CheckMetadataAsync(file, token).ConfigureAwait(false);
        var current = await RemoteDigestAsync(file, TransferStage.VerifyingRemote, progress, token).ConfigureAwait(false);
        if (!current.AsSpan().SequenceEqual(expected))
            throw new IOException("Remote file contents changed during transfer.");
        await CheckMetadataAsync(file, token).ConfigureAwait(false);
    }
}

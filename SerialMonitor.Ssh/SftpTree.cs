using System.Security.Cryptography;
using Renci.SshNet.Sftp;

namespace SerialMonitor.Ssh;

public readonly record struct TransferResult(int Completed, int Skipped)
{
    public static TransferResult operator +(TransferResult a, TransferResult b) =>
        new(a.Completed + b.Completed, a.Skipped + b.Skipped);
}

public sealed partial class SftpService
{
    private static RemoteEntry Describe(ISftpFile item) =>
        new(item.Name, item.FullName, item.IsDirectory && !item.IsSymbolicLink,
            item.IsRegularFile && !item.IsSymbolicLink, item.Length)
        {
            ModifiedUtc = item.LastWriteTimeUtc,
            Mode = ReadMode(item)
        };

    private static void CheckDepth(int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 64) throw new IOException("Directory nesting exceeds 64 levels.");
    }

    // Validate each component before descending. A link must never redirect
    // a recursive operation, even if the server canonicalizes before LSTAT.
    private async Task CheckDirectoryAsync(string path, CancellationToken token)
    {
        if (path == "/") return;
        var item = await _client.GetAsync(path, token).ConfigureAwait(false);
        if (!item.IsDirectory || item.IsSymbolicLink || item.FullName != path)
            throw new IOException($"Directory changed or is a link: {path}");
    }

    private static void CheckSelection(RemoteEntry entry, ISftpFile item)
    {
        // Compare the path and metadata the user actually selected. Also
        // reject redirects when a point lookup canonicalizes a symbolic link.
        if (Describe(item) != entry)
            throw new IOException($"Remote item changed. Refresh and select it again: {entry.Path}");
    }

    public async Task CreateFolderAsync(string parent, string name, CancellationToken token)
    {
        var path = Child(parent, name);
        await CheckDirectoryAsync(parent, token).ConfigureAwait(false);
        if (await FindAsync(path, token).ConfigureAwait(false) is not null)
            throw new IOException($"Already exists: {path}");
        await _client.CreateDirectoryAsync(path, token).ConfigureAwait(false);
    }

    private async Task<List<ISftpFile>> ChildrenAsync(string directory, CancellationToken token)
    {
        await CheckDirectoryAsync(directory, token).ConfigureAwait(false);
        var entries = new List<ISftpFile>();
        await foreach (var child in EntriesAsync(directory, strict: true, token).ConfigureAwait(false))
        {
            if (entries.Count >= 10000) throw new IOException($"Over 10,000 entries: {directory}");
            entries.Add(child);
        }
        return entries;
    }

    public Task<TransferResult> UploadTreeAsync(string source, string directory, Func<string, Task<bool>> overwrite,
        Action<string, TransferProgress> progress, CancellationToken token) =>
        UploadTreeAsync([source], directory, overwrite, progress, token);

    public async Task<TransferResult> UploadTreeAsync(IReadOnlyList<string> sources, string directory, Func<string, Task<bool>> overwrite,
        Action<string, TransferProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await CheckDirectoryAsync(directory, token).ConfigureAwait(false);
        if (sources.Count == 0) return default;
        if (sources is [var single])
        {
            var attributes = File.GetAttributes(single);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) return new(0, 1);
            if (!attributes.HasFlag(FileAttributes.Directory))
            {
                var name = Path.GetFileName(single);
                return await UploadAsync(single, directory, overwrite, p => progress(name, p), token)
                    .ConfigureAwait(false) ? new(1, 0) : new(0, 1);
            }
        }

        // Two different local trees with the same leaf would race for the same remote paths.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in sources)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (!names.Add(name)) throw new IOException($"Duplicate destination: {Child(directory, name)}");
        }
        var listing = new Dictionary<string, ISftpFile>(StringComparer.Ordinal);
        await foreach (var item in EntriesAsync(directory, strict: false, token).ConfigureAwait(false))
        {
            if (names.Contains(item.Name)) listing.Add(item.Name, item);
            if (listing.Count == names.Count) break;
        }

        using var plan = new TransferPlan();
        TransferResult initial = default;
        foreach (var source in sources)
            initial += await PlanUploadAsync(source, directory, listing, 0, plan, token).ConfigureAwait(false);
        var label = sources.Count == 1 ? names.Single() : "";
        return await TransferFilesAsync(plan, initial, TransferStage.UploadingBatch, overwrite,
            p => progress(label, p), token).ConfigureAwait(false);
    }

    private async Task<TransferResult> PlanUploadAsync(string path, string directory,
        Dictionary<string, ISftpFile> listing, int depth, TransferPlan plan, CancellationToken token)
    {
        CheckDepth(depth, token);
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) return new(0, 1);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var target = Child(directory, name);
        var existing = listing.GetValueOrDefault(name);
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            if (existing is { IsRegularFile: false } or { IsSymbolicLink: true })
                throw new IOException($"Destination is not a regular file: {target}");
            var file = new FileInfo(path);
            plan.Add(new(path, name, directory, file.Length, existing is not null, file.LastWriteTimeUtc, depth));
            return default;
        }
        // One listing per folder, not a full SFTP scan for every sibling.
        // A file missing from this snapshot still uses non-overwriting rename.
        Dictionary<string, ISftpFile> children;
        if (existing is null)
        {
            await _client.CreateDirectoryAsync(target, token).ConfigureAwait(false);
            await CheckDirectoryAsync(target, token).ConfigureAwait(false);
            children = new(StringComparer.Ordinal);
        }
        else
        {
            if (!existing.IsDirectory || existing.IsSymbolicLink) throw new IOException($"Not a directory: {target}");
            children = (await ChildrenAsync(target, token).ConfigureAwait(false)).ToDictionary(e => e.Name, StringComparer.Ordinal);
        }
        var result = new TransferResult(1, 0);
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
            result += await PlanUploadAsync(child, target, children, depth + 1, plan, token).ConfigureAwait(false);
        return result;
    }

    public async Task<TransferResult> DownloadTreeAsync(IReadOnlyList<RemoteEntry> entries, string directory,
        Func<string, Task<bool>> overwrite, Action<string, TransferProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (entries is [{ File: true } single])
        {
            CheckDownloadDirectory(directory);
            return await DownloadAsync(single, directory, overwrite, p => progress(single.Name, p), token)
                .ConfigureAwait(false) ? new(1, 0) : new(0, 1);
        }

        using var plan = new TransferPlan();
        var initial = await PlanDownloadsAsync(entries, directory, 0, plan, token).ConfigureAwait(false);
        var label = entries.Count == 1 ? entries[0].Name : "";
        return await TransferFilesAsync(plan, initial, TransferStage.DownloadingBatch, overwrite,
            p => progress(label, p), token).ConfigureAwait(false);
    }

    private async Task<TransferResult> TransferFilesAsync(TransferPlan plan, TransferResult initial, TransferStage stage,
        Func<string, Task<bool>> overwrite, Action<TransferProgress> progress, CancellationToken token)
    {
        var batch = new TransferBatch(plan, initial, stage, progress);
        using var prompt = new SemaphoreSlim(1, 1);
        // Pipeline independent transfers on this SFTP channel. Each worker owns its
        // streams and .part file. A failure cancels and joins the other workers.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token };
        await Parallel.ForEachAsync(plan.Files(), options, async (item, ct) =>
        {
            async Task<bool> Confirm(string path)
            {
                await prompt.WaitAsync(ct).ConfigureAwait(false);
                try { return await overwrite(path).ConfigureAwait(false); }
                finally { prompt.Release(); }
            }

            var report = batch.Track(item.Length);
            bool saved;
            if (stage == TransferStage.UploadingBatch)
            {
                // Never turn a late arrival into a replacement. Reopen known
                // destinations to snapshot the version shown for confirmation.
                var original = item.DestinationExisted
                    ? await ReadRegularFileAsync(Child(item.Directory, item.Name), ct).ConfigureAwait(false) : null;
                saved = await UploadKnownAsync(item.Source, item.Directory, original, Confirm, report, ct, item)
                    .ConfigureAwait(false);
            }
            else
            {
                CheckDownloadDirectory(item.Directory);
                var entry = new RemoteEntry(item.Name, item.Source, false, true, item.Length);
                saved = await DownloadAsync(entry, item.Directory, Confirm, report, ct).ConfigureAwait(false);
            }
            batch.FinishFile(saved, item.Length);
        }).ConfigureAwait(false);
        return batch.Finish();
    }

    private static void CheckDownloadDirectory(string directory)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Download directory is a link: {directory}");
    }

    private async Task<TransferResult> PlanDownloadsAsync(IReadOnlyList<RemoteEntry> entries, string directory,
        int depth, TransferPlan plan, CancellationToken token)
    {
        CheckDepth(depth, token);
        CheckDownloadDirectory(directory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
            if (!IsLocalName(entry.Name) || !names.Add(entry.Name))
                throw new IOException($"Invalid or duplicate Windows name: {entry.Name}");

        TransferResult result = default;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Directory)
            {
                var children = await ChildrenAsync(entry.Path, token).ConfigureAwait(false);
                var target = Path.Combine(directory, entry.Name);
                Directory.CreateDirectory(target);
                result += new TransferResult(1, 0) +
                    await PlanDownloadsAsync(children.Select(Describe).ToArray(), target, depth + 1, plan, token).ConfigureAwait(false);
            }
            else if (entry.File) plan.Add(new(entry.Path, entry.Name, directory, entry.Length));
            else result += new TransferResult(0, 1);
        }
        return result;
    }

    public Task PasteAsync(RemoteEntry entry, string directory, bool move,
        Action<string, TransferProgress> progress, CancellationToken token) =>
        PasteAsync([entry], directory, move, progress, token);

    public async Task PasteAsync(IReadOnlyList<RemoteEntry> entries, string directory, bool move,
        Action<string, TransferProgress> progress, CancellationToken token)
    {
        var plan = new List<(RemoteEntry Entry, string Target)>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if ((!entry.File && !entry.Directory) || Child(ParentOf(entry.Path), entry.Name) != entry.Path)
                throw new IOException($"Invalid paste source: {entry.Path}");
            var target = Child(directory, entry.Name);
            if (entry.Directory && target.StartsWith(entry.Path + "/", StringComparison.Ordinal))
                throw new IOException("Cannot paste a folder inside itself.");
            if (target == entry.Path)
            {
                if (move) continue;
                var suffix = entry.Directory ? "" : Path.GetExtension(entry.Name);
                target = Child(directory, entry.Name[..^suffix.Length] + " (copy)" + suffix);
            }
            if (!targets.Add(target)) throw new IOException($"Duplicate destination: {target}");
            plan.Add((entry, target));
        }
        if (plan.Count == 0) return;

        // A single pass catches existing names (including dangling links)
        // before the first change, without caching the whole directory.
        await CheckDirectoryAsync(directory, token).ConfigureAwait(false);
        await foreach (var item in EntriesAsync(directory, strict: false, token).ConfigureAwait(false))
            if (targets.Contains(item.FullName)) throw new IOException($"Already exists: {item.FullName}");

        foreach (var (entry, target) in plan)
        {
            token.ThrowIfCancellationRequested();
            // Recheck each source at use time, even after a long preceding copy.
            await CheckDirectoryAsync(directory, token).ConfigureAwait(false);
            var source = await _client.GetAsync(entry.Path, token).ConfigureAwait(false);
            CheckSelection(entry, source);
            token.ThrowIfCancellationRequested();
            // A late collision must fail the standard non-overwriting rename.
            // Never emulate a failed move by copying and deleting the original.
            if (move) source.MoveTo(target);
            else await CopyItemAsync(entry, target, 0, progress, token).ConfigureAwait(false);
        }
    }

    private async Task CopyItemAsync(RemoteEntry entry, string target, int depth,
        Action<string, TransferProgress> progress, CancellationToken token)
    {
        CheckDepth(depth, token);
        if (entry.Directory)
        {
            var children = await ChildrenAsync(entry.Path, token).ConfigureAwait(false);
            await _client.CreateDirectoryAsync(target, token).ConfigureAwait(false);
            await CheckDirectoryAsync(target, token).ConfigureAwait(false);
            foreach (var child in children)
                await CopyItemAsync(Describe(child), Child(target, child.Name), depth + 1, progress, token).ConfigureAwait(false);
            return;
        }
        if (!entry.File) throw new IOException($"Unsupported file: {entry.Path}");
        var source = await ReadRegularFileAsync(entry.Path, token).ConfigureAwait(false);
        var pending = Child(ParentOf(target), $".sm-{Guid.NewGuid():N}.part");
        void Report(TransferProgress p) => progress(entry.Name, p);
        var owned = false;
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var input = await OpenReadAsync(entry.Path, token).ConfigureAwait(false);
            try
            {
                await using var output = await _client.OpenAsync(pending, FileMode.CreateNew, FileAccess.Write, token).ConfigureAwait(false);
                owned = true;
                _client.ChangePermissions(pending, 600);
                await TransferStream.CopyAsync(input, output, source.Length, Report, token, digest).ConfigureAwait(false);
            }
            finally { await CloseReadAsync(input, token).ConfigureAwait(false); }
            await VerifyRemoteAsync(source, digest.GetHashAndReset(), Report, token).ConfigureAwait(false);
            _client.ChangePermissions(pending, Permissions(source));
            token.ThrowIfCancellationRequested();
            await _client.RenameFileAsync(pending, target, token).ConfigureAwait(false);
            owned = false;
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

    public async Task DeleteTreeAsync(RemoteEntry entry, CancellationToken token)
    {
        await CheckDirectoryAsync(ParentOf(entry.Path), token).ConfigureAwait(false);
        var item = await FindAsync(entry.Path, token).ConfigureAwait(false) ?? throw new FileNotFoundException(entry.Path);
        CheckSelection(entry, item);
        await DeleteItemAsync(item, 0, token).ConfigureAwait(false);
    }

    private async Task DeleteItemAsync(ISftpFile item, int depth, CancellationToken token)
    {
        CheckDepth(depth, token);
        if (item.IsDirectory && !item.IsSymbolicLink)
        {
            foreach (var child in await ChildrenAsync(item.FullName, token).ConfigureAwait(false))
                await DeleteItemAsync(child, depth + 1, token).ConfigureAwait(false);
        }
        await item.DeleteAsync(token).ConfigureAwait(false);
    }
}

namespace SerialMonitor.Ssh;

// The snapshot belongs to the version shown for confirmation, not the version
// present when the user finally answers the prompt.
internal sealed class DownloadDestination
{
    private readonly FileInfo _original;
    private readonly byte[]? _digest;

    private DownloadDestination(FileInfo original, byte[]? digest) => (_original, _digest) = (original, digest);

    internal static async Task<DownloadDestination?> ConfirmAsync(string path, Func<string, Task<bool>> overwrite,
        CancellationToken token, Action<TransferProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        var original = new FileInfo(path);
        if (!original.Exists) return new(original, null);

        byte[] digest;
        using (var input = OpenRead(original))
        {
            digest = await TransferStream.DigestAsync(input, original.Length, TransferStage.CheckingDestination,
                progress, token).ConfigureAwait(false);
            CheckMetadata(original);
        }
        token.ThrowIfCancellationRequested();
        return await overwrite(path).ConfigureAwait(false) ? new(original, digest) : null;
    }

    internal async Task PublishAsync(string pending, CancellationToken token, Action<TransferProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        if (_digest is not null)
        {
            using var input = OpenRead(_original);
            var current = await TransferStream.DigestAsync(input, _original.Length, TransferStage.VerifyingLocal,
                progress, token).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(_digest))
                throw new IOException("Destination contents changed during download.");
            progress(new(0, 0, 0, TransferStage.Saving));
            CheckMetadata(_original);
        }
        else progress(new(0, 0, 0, TransferStage.Saving));

        // No overwrite if the path did not exist when the download started.
        token.ThrowIfCancellationRequested();
        File.Move(pending, _original.FullName, overwrite: _digest is not null);
    }

    private static FileStream OpenRead(FileInfo original)
    {
        CheckMetadata(original);
        // On Windows deny writers and replacement while hashing. Release the
        // handle before showing a dialog or moving the completed file.
        return new FileStream(original.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static void CheckMetadata(FileInfo original)
    {
        // FileInfo caches the original stat. Always query a fresh instance for comparison.
        var current = new FileInfo(original.FullName);
        if (!current.Exists || (original.Attributes | current.Attributes).HasFlag(FileAttributes.ReparsePoint) ||
            current.Length != original.Length || current.LastWriteTimeUtc != original.LastWriteTimeUtc)
            throw new IOException("Destination changed during download or is a link.");
    }
}

using System.Security.Cryptography;

namespace SerialMonitor.Ssh;

// The snapshot belongs to the version shown for confirmation, not the version
// present when the user finally answers the prompt.
internal sealed class DownloadDestination
{
    private readonly FileInfo _original;
    private readonly byte[]? _digest;

    private DownloadDestination(FileInfo original, byte[]? digest) => (_original, _digest) = (original, digest);

    internal static async Task<DownloadDestination?> ConfirmAsync(string path, Func<string, Task<bool>> overwrite,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = new FileInfo(path);
        if (!original.Exists) return new(original, null);

        var digest = await ReadDigestAsync(original, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await overwrite(path).ConfigureAwait(false) ? new(original, digest) : null;
    }

    internal async Task PublishAsync(string pending, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_digest is not null)
        {
            var current = await ReadDigestAsync(_original, token).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(_digest))
                throw new IOException("Destination contents changed during download.");
        }

        // No overwrite if the path did not exist when the download started.
        token.ThrowIfCancellationRequested();
        File.Move(pending, _original.FullName, overwrite: _digest is not null);
    }

    private static async Task<byte[]> ReadDigestAsync(FileInfo original, CancellationToken token)
    {
        CheckMetadata(original);
        // On Windows deny writers and replacement while hashing. Release the
        // handle before showing a dialog or moving the completed file.
        using var input = new FileStream(original.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
        CheckMetadata(original);
        return digest;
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

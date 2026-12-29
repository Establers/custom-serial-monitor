using System.Diagnostics;
using System.Security.Cryptography;

namespace SerialMonitor.Ssh;

public enum TransferStage
{
    Transferring,
    CheckingDestination,
    VerifyingRemote,
    VerifyingLocal,
    Saving,
    Completed,
    DownloadingBatch,
    UploadingBatch
}

// Bytes and Length belong to the current pass or the combined work of a batch.
// Only publication completes the operation, including for an empty file.
public readonly record struct TransferProgress(long Bytes, long Length, double BytesPerSecond,
    TransferStage Stage = TransferStage.Transferring)
{
    public int ProcessedItems { get; init; }
    public int TotalItems { get; init; }

    public int? Percent => Stage switch
    {
        TransferStage.Completed => 100,
        TransferStage.Saving => null,
        TransferStage.DownloadingBatch or TransferStage.UploadingBatch when Length == 0 && TotalItems > 0 =>
            Math.Min(99, (int)(100d * ProcessedItems / TotalItems)),
        _ when Length == 0 => null,
        _ => Math.Min(99, (int)(100d * Bytes / Length))
    };
}

internal static class TransferStream
{
    internal static async Task<byte[]> DigestAsync(Stream input, long length, TransferStage stage,
        Action<TransferProgress> progress, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await CopyAsync(input, Stream.Null, length, progress, token, digest, stage).ConfigureAwait(false);
        return digest.GetHashAndReset();
    }

    internal static async Task CopyAsync(Stream input, Stream output, long length, Action<TransferProgress> progress,
        CancellationToken token, IncrementalHash? digest = null, TransferStage stage = TransferStage.Transferring)
    {
        token.ThrowIfCancellationRequested();
        progress(new(0, length, 0, stage));
        var clock = Stopwatch.StartNew();
        // Always probe EOF, including empty files. Tiny files do not need
        // two full-size copy buffers allocated for transfer and verification.
        var buffer = new byte[(int)Math.Clamp(length, 1, 65536)];
        long total = 0, next = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) break;
            total += count;
            if (total > length) throw new IOException("Source grew during transfer.");
            digest?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (clock.ElapsedMilliseconds >= next)
            {
                progress(new(total, length, total / Math.Max(clock.Elapsed.TotalSeconds, .001), stage));
                next = clock.ElapsedMilliseconds + 100;
            }
        }
        if (total != length) throw new EndOfStreamException("Source ended during transfer.");
        await output.FlushAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }
}

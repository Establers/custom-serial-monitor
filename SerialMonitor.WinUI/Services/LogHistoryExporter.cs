using System.Diagnostics;
using System.Globalization;
using System.Text;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

public sealed class LogHistoryExporter : ILogHistoryExporter
{
    public async Task ExportAsync(string path, IReadOnlyList<LogLine> snapshot, CancellationToken cancellationToken,
        IProgress<LogHistoryExportProgress>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(snapshot);

        cancellationToken.ThrowIfCancellationRequested();
        using var reservation = LogPathReservation.Acquire(path);
        await Task.Run(() => ExportCoreAsync(reservation.FullPath, snapshot, cancellationToken, progress), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task ExportCoreAsync(string destination, IReadOnlyList<LogLine> snapshot, CancellationToken cancellationToken,
        IProgress<LogHistoryExportProgress>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var replaceExisting = File.Exists(destination);
        var temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, $".serial-history-{Guid.NewGuid():N}.tmp");
        var totalRecords = snapshot.Count;
        var writtenRecords = 0;
        var reportedAt = Stopwatch.GetTimestamp();
        try
        {
            // Reject a live writer now, even if it will rotate or close before
            // commit. Keep an existing target readable but stable while streaming.
            using (replaceExisting ? File.OpenHandle(destination, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 64 * 1024))
            {
                progress?.Report(new(0, totalRecords));
                var prefixBuffer = new char[64];
                var prefixLength = 0;
                var previousTime = default(DateTimeOffset);
                var previousDirection = default(LogDirection);
                var batch = new char[32 * 1024];
                var used = 0;
                var newline = writer.NewLine;
                foreach (var line in snapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Lines parsed from one RX completion often share their prefix.
                    if (prefixLength == 0 || line.Timestamp != previousTime || line.Direction != previousDirection)
                    {
                        prefixLength = FormatPrefix(line, prefixBuffer);
                        previousTime = line.Timestamp;
                        previousDirection = line.Direction;
                    }

                    var length = (long)prefixLength + line.FileText.Length + newline.Length;
                    if (used != 0 && length > batch.Length - used)
                    {
                        await writer.WriteAsync(batch.AsMemory(0, used), cancellationToken).ConfigureAwait(false);
                        used = 0;
                    }
                    if (length > batch.Length)
                    {
                        // Oversized payloads bypass the batch without enlarging it.
                        await writer.WriteAsync(prefixBuffer.AsMemory(0, prefixLength), cancellationToken).ConfigureAwait(false);
                        await writer.WriteLineAsync(line.FileText.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        prefixBuffer.AsSpan(0, prefixLength).CopyTo(batch.AsSpan(used));
                        used += prefixLength;
                        line.FileText.AsSpan().CopyTo(batch.AsSpan(used));
                        used += line.FileText.Length;
                        newline.AsSpan().CopyTo(batch.AsSpan(used));
                        used += newline.Length;
                    }
                    writtenRecords++;
                    if (progress is not null && (used == 0 || (writtenRecords & 255) == 0) &&
                        Stopwatch.GetElapsedTime(reportedAt) >= TimeSpan.FromMilliseconds(100))
                    {
                        progress.Report(new(writtenRecords, totalRecords));
                        reportedAt = Stopwatch.GetTimestamp();
                    }
                }

                if (used != 0)
                    await writer.WriteAsync(batch.AsMemory(0, used), cancellationToken).ConfigureAwait(false);
                progress?.Report(new(writtenRecords, totalRecords));
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // If another tab created the file during export, it was never approved for replacement.
            File.Move(temporaryPath, destination, overwrite: replaceExisting);
            progress?.Report(new(writtenRecords, totalRecords, IsCompleted: true));
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static int FormatPrefix(LogLine line, char[] buffer)
    {
        buffer[0] = '[';
        if (!line.Timestamp.LocalDateTime.TryFormat(buffer.AsSpan(1), out var timestampLength,
            LogLine.GetTimestampFormatPattern(TimestampDisplayFormat.DateTimeMilliseconds), CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("Log timestamp exceeds the export prefix buffer.");
        }

        var offset = 1 + timestampLength;
        buffer[offset++] = ']';
        buffer[offset++] = ' ';
        var direction = line.DirectionText;
        direction.AsSpan().CopyTo(buffer.AsSpan(offset));
        offset += direction.Length;
        buffer[offset++] = ' ';
        return offset;
    }
}

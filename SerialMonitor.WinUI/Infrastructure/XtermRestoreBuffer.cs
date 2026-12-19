using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Infrastructure;

// Only the used UTF-16LE prefix is copied to the read-only WebView mapping.
// One bounded scratch buffer belongs to the active, acknowledged restore.
internal sealed class XtermRestoreBuffer(int capacity) : IDisposable
{
    private readonly byte[] _bytes = ArrayPool<byte>.Shared.Rent(checked(capacity * sizeof(char)));
    public int Capacity => capacity;
    public int Length { get; private set; }
    public Span<char> Characters => MemoryMarshal.Cast<byte, char>(_bytes).Slice(0, capacity);
    public int ByteCount => Length * sizeof(char);
    public byte[] Bytes => _bytes;

    public override string ToString() => new(Characters[..Length]);

    public int Commit(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, capacity);
        return Length = length;
    }

    internal readonly record struct Group(int Batches, int Lines, int TextLength);

    public Group Pack(ReadOnlySpan<LogTextBatch> source, int maxLines)
    {
        var text = Characters;
        var count = 0;
        var lines = 0;
        Length = 0;
        long? retained = null;
        Span<char> marker = stackalloc char[32];
        var markerLength = 0;
        foreach (var batch in source)
        {
            if (batch.LineCount <= 0 || batch.IsPrefixTrimOnly || batch.AppendedText.Length > capacity - Length)
                break;
            var part = batch.AppendedText.AsSpan();
            var rowCount = Math.Max(batch.LineCount, part.Count('\n') + (part.EndsWith("\n") || part.IsEmpty ? 0 : 1));
            if (rowCount > maxLines - lines) break;
            var boundary = batch.FirstRetainedLineId ?? retained;
            var reserved = markerLength;
            if (boundary != retained)
                marker.TryWrite(CultureInfo.InvariantCulture, $"\u001b]779;{boundary}\a", out reserved);
            if (part.Length > capacity - Length - reserved) break;
            part.CopyTo(text[Length..]);
            Length += part.Length;
            retained = boundary;
            markerLength = reserved;
            lines += rowCount;
            count++;
        }
        var group = new Group(count, lines, Length);
        // The last candidate may not have fitted, so format only the accepted ID.
        if (retained is long first)
        {
            text[Length..].TryWrite(CultureInfo.InvariantCulture, $"\u001b]779;{first}\a", out var written);
            Length += written;
        }
        return group;
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes, clearArray: true);
}

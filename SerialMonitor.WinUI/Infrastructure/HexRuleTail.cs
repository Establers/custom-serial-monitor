using System.Buffers;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Immutable byte suffixes: at most pattern.Length - 1 bytes per rule. A suffix
// alone cannot repeat a match, and an unterminated HEX group cannot grow it.
internal static class HexRuleTail
{
    // Both sides of this window are shorter than the pattern. Any match
    // therefore crosses the boundary. Return the number of bytes in the tail.
    internal static int MatchedPrefixLength(ReadOnlySpan<byte> tail, ReadOnlySpan<byte> bytes,
        ReadOnlySpan<byte> pattern)
    {
        if (tail.IsEmpty || bytes.Length < pattern.Length - tail.Length) return 0;
        var head = bytes[..Math.Min(bytes.Length, pattern.Length - 1)];
        var length = checked(tail.Length + head.Length);
        byte[]? rented = null;
        Span<byte> window = length <= 512
            ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
        try
        {
            tail.CopyTo(window);
            head.CopyTo(window[tail.Length..]);
            var index = window.IndexOf(pattern);
            return index < 0 ? 0 : tail.Length - index;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    // The retained suffix may itself span several short reads. Never mutate
    // an earlier suffix: the retained screen history can still reference it.
    internal static byte[] Keep(byte[]? tail, ReadOnlySpan<byte> bytes, int limit)
    {
        if (limit <= 0) return [];
        if (bytes.Length >= limit)
        {
            var suffix = bytes[^limit..];
            return tail is not null && suffix.SequenceEqual(tail) ? tail : suffix.ToArray();
        }

        var carry = Math.Min(tail?.Length ?? 0, limit - bytes.Length);
        if (carry == 0) return bytes.ToArray();
        var result = new byte[carry + bytes.Length];
        tail.AsSpan()[^carry..].CopyTo(result);
        bytes.CopyTo(result.AsSpan(carry));
        return result;
    }

    private static byte[] Join(byte[]? prefix, byte[]? bytes)
    {
        if (prefix is not { Length: > 0 }) return bytes ?? [];
        if (bytes is not { Length: > 0 }) return prefix;
        var joined = new byte[checked(prefix.Length + bytes.Length)];
        prefix.CopyTo(joined, 0);
        bytes.CopyTo(joined, prefix.Length);
        return joined;
    }

    internal static byte[] Keep(byte[] bytes, int limit) =>
        limit <= 0 ? [] : bytes.AsSpan(Math.Max(0, bytes.Length - limit)).ToArray();

    internal static LogLine WithPrefix(LogLine line, byte[]? prefix)
    {
        if (prefix is not { Length: > 0 }) return line;
        var bytes = Join(prefix, line.RawBytes);
        var text = HexFormatter.Format(bytes);
        return new LogLine(line.Timestamp, line.Direction, text, bytes, line.SequenceNumber,
            line.IsPartialRxSegment, line.IsPartialRxTerminator, contentMode: line.ContentMode,
            isRxStreamBoundary: line.IsRxStreamBoundary).OnStream(line.RxStreamId, line.Receipt, line.IsExternalInput);
    }
}

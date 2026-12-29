namespace SerialMonitor.Ssh;

// Use bounded, independently readable pages. No line index or open SFTP
// handle has to survive while a tab is idle.
internal static class RemoteTextPages
{
    internal const int PageBytes = 2 * 1024 * 1024;
    private const int LookBehind = 4096;

    // Every editable document must include the full file for hashing and saving.
    internal static long Count(long length) => length < RemoteTextFile.MaxBytes ? 1 : 1 + (length - 1) / PageBytes;

    internal static async Task<ReadOnlyMemory<byte>> ReadAsync(
        Stream input, long length, long page, CancellationToken token)
    {
        var count = Count(length);
        if (page < 0 || page >= count) throw new ArgumentOutOfRangeException(nameof(page));
        token.ThrowIfCancellationRequested();
        // Balance the ranges so even the last page has room for the lookbehind.
        long Boundary(long index) => (length / count) * index + Math.Min(index, length % count);
        var start = Boundary(page);
        var end = Boundary(page + 1);
        var offset = start == 0 ? 0 : start - LookBehind;
        var bytes = new byte[checked((int)(end - offset)) + (end == length ? 0 : 1)];
        if (offset != 0) input.Seek(offset, SeekOrigin.Begin);
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var from = start == 0 ? 0 : Cut(bytes, LookBehind);
        var to = end == length ? bytes.Length : Cut(bytes, (int)(end - offset));
        return bytes.AsMemory(from, to - from);
    }

    // Both adjacent reads make the same cut. Prefer whole lines, falling
    // back to a UTF-8 character boundary for a very long line.
    private static int Cut(ReadOnlySpan<byte> bytes, int at)
    {
        var newline = bytes.Slice(at - LookBehind, LookBehind).LastIndexOf((byte)'\n');
        if (newline >= 0) return at - LookBehind + newline + 1;
        if (bytes[at - 1] == '\r' && bytes[at] == '\n') return at - 1;
        var first = at;
        while ((bytes[first] & 0xc0) == 0x80)
        {
            if (at - first == 3) throw new RemoteTextException(RemoteTextError.PagedEncoding);
            first--;
        }
        return first;
    }
}

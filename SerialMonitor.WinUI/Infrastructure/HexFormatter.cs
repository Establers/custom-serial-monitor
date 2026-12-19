namespace SerialMonitor.WinUI.Infrastructure;

public static class HexFormatter
{
    private const string Digits = "0123456789ABCDEF";

    public static string Format(byte[]? bytes) => Format(bytes.AsSpan());

    public static string Format(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        return string.Create(checked(bytes.Length * 3 - 1), bytes, WriteBytes);
    }

    internal static string Preview(ReadOnlySpan<byte> bytes, int limit)
    {
        if (bytes.Length <= limit) return Format(bytes);
        return string.Create(checked(limit * 3 - 1 + 4), bytes[..limit], static (destination, source) =>
        {
            WriteBytes(destination[..^4], source);
            " ...".AsSpan().CopyTo(destination[^4..]);
        });
    }

    private static void WriteBytes(Span<char> destination, ReadOnlySpan<byte> source)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var offset = i * 3;
            if (i > 0) destination[offset - 1] = ' ';
            destination[offset] = Digits[source[i] >> 4];
            destination[offset + 1] = Digits[source[i] & 15];
        }
    }
}

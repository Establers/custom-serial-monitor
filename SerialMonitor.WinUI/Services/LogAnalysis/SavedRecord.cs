using System.Globalization;
using System.Text;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal enum RecordIssue { None, Invalid, InvalidHex, Incomplete, TooLong }

// The viewport must never retain the decoded bytes of a multi-MiB record.
internal readonly record struct RecordPreview(long Number, int File, long LineNumber, DateTimeOffset? At,
    string Direction, string Body, RecordIssue Issue);

internal sealed record LogInterpretation(bool RxHex, bool TxHex, long From = 1, long Through = long.MaxValue)
{
    internal bool AsHex(long row, LogDirection direction) =>
        row >= From && row <= Through && (direction == LogDirection.Rx ? RxHex : direction == LogDirection.Tx && TxHex);
}

internal readonly record struct SavedRecord(long Number, int File, long LineNumber, LogLine? Line, string Body,
    RecordIssue Issue = RecordIssue.None)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaxRecordBytes = 8 * 1024 * 1024;
    private const int PreviewCharacters = 512;
    // BOM, longest header, up to three UTF-8 bytes per UTF-16 code unit,
    // and room to detect truncation, even beside a surrogate pair.
    internal const int PreviewBytes = 64 + PreviewCharacters * 3;
    internal bool IsData => Line?.Direction is LogDirection.Rx or LogDirection.Tx && Line.RawBytes is not { Length: 0 };
    internal bool BreaksStream => Issue != RecordIssue.None || (Line?.Direction == LogDirection.System &&
        (Body.StartsWith("RX data gap:", StringComparison.OrdinalIgnoreCase) ||
         Body.StartsWith("VIEW PAUSE FAILED -", StringComparison.OrdinalIgnoreCase) ||
         Body.StartsWith("VIEW RESUMED - PS ", StringComparison.OrdinalIgnoreCase) &&
             !Body.StartsWith("VIEW RESUMED - PS 0 ", StringComparison.OrdinalIgnoreCase) ||
         Body.Contains("Unexpected disconnect", StringComparison.OrdinalIgnoreCase) ||
         Body.Contains("reconnected", StringComparison.OrdinalIgnoreCase) ||
         Body.Contains("records also omitted from file", StringComparison.OrdinalIgnoreCase) ||
         Body.Contains("Serial configuration:", StringComparison.OrdinalIgnoreCase) ||
         Body.Contains("file logging paused", StringComparison.OrdinalIgnoreCase)));

    internal static bool TryHeader(ReadOnlySpan<byte> raw, out DateTimeOffset time, out LogDirection direction,
        out bool external, out int start)
    {
        time = default;
        direction = LogDirection.Rx;
        external = false;
        start = 0;
        if (raw.Length < 30 || raw[0] != '[' || raw[24] != ']' || raw[25] != ' ') return false;
        var prefix = raw[26..];
        if (prefix.StartsWith("RX < "u8)) start = 31;
        else if (prefix.StartsWith("TX > "u8)) { direction = LogDirection.Tx; start = 31; }
        else if (prefix.StartsWith("EXT RX < "u8)) { external = true; start = 35; }
        else if (prefix.StartsWith("MARK > "u8)) { direction = LogDirection.Mark; start = 33; }
        else if (prefix.StartsWith("SYS "u8)) { direction = LogDirection.System; start = 30; }
        else return false;

        Span<char> stamp = stackalloc char[23];
        Encoding.ASCII.GetChars(raw.Slice(1, 23), stamp);
        // No time zone is recorded. Keep wall clock values independent of the analysis machine.
        return DateTimeOffset.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out time);
    }

    internal static RecordPreview Preview(long row, int file, long line, ReadOnlySpan<byte> raw,
        LogInterpretation mode, RecordIssue issue, bool validated)
    {
        if (line == 1 && raw.StartsWith(Encoding.UTF8.Preamble)) raw = raw[3..];
        if (raw.EndsWith("\r"u8)) raw = raw[..^1];
        if (issue != RecordIssue.None || !TryHeader(raw, out var time, out var direction, out _, out var start))
            return new(row, file, line, null, "—", Prefix(raw), issue == RecordIssue.None ? RecordIssue.Invalid : issue);

        var payload = raw[start..];
        // A block with no issues was completely validated during indexing
        // and its signature was verified again by Cursor.Load. For mixed
        // blocks, preserve the verdict even if the bad byte is offscreen.
        if (!validated)
        {
            try { _ = Utf8.GetCharCount(payload); }
            catch (DecoderFallbackException) { return new(row, file, line, null, "—", Prefix(raw), RecordIssue.Invalid); }
            if (mode.AsHex(row, direction) && !(direction == LogDirection.Rx && payload.IsEmpty) &&
                !IsHexSample(payload, clipped: false)) issue = RecordIssue.InvalidHex;
        }
        return new(row, file, line, time, Encoding.ASCII.GetString(raw[26..(start - 1)]), Prefix(payload), issue);
    }

    private static string Prefix(ReadOnlySpan<byte> utf8)
    {
        // Decode only enough UTF-8 to fill the display, plus a truncation
        // indicator. No string allocation proportional to source row size.
        const int limit = PreviewCharacters;
        if (utf8.Length <= limit) return Encoding.UTF8.GetString(utf8);
        Span<char> chars = stackalloc char[limit];
        System.Text.Unicode.Utf8.ToUtf16(utf8, chars, out int consumed, out int used);
        return consumed == utf8.Length ? new string(chars[..used]) : string.Concat(chars[..used], " …");
    }

    internal static SavedRecord Parse(long row, int file, long line, ReadOnlySpan<byte> raw, LogInterpretation mode,
        RecordIssue issue = RecordIssue.None)
    {
        if (line == 1 && raw.StartsWith(Encoding.UTF8.Preamble)) raw = raw[3..];
        if (raw.EndsWith("\r"u8)) raw = raw[..^1];
        if (issue != RecordIssue.None || !TryHeader(raw, out var time, out var direction, out var external, out var start))
            return new(row, file, line, null, Encoding.UTF8.GetString(raw), issue == RecordIssue.None ? RecordIssue.Invalid : issue);
        var payload = raw[start..];
        string text;
        try { text = Utf8.GetString(payload); }
        catch (DecoderFallbackException) { return new(row, file, line, null, Encoding.UTF8.GetString(raw), RecordIssue.Invalid); }
        bool hex = mode.AsHex(row, direction);
        byte[]? bytes = null;
        // History export can include an empty RX record at the end of a HEX
        // group. It carries no bytes and is not evidence of a disconnect.
        if (hex && direction == LogDirection.Rx && payload.IsEmpty) bytes = [];
        else if (hex && !TryHex(payload, out bytes)) issue = RecordIssue.InvalidHex;
        // File row numbers include TX/markers. They aren't RX stream sequence numbers.
        var record = new LogLine(time, direction, text, bytes,
            contentMode: hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal).OnStream(external ? 2 : 1, external: external);
        return new(row, file, line, record, text, issue);
    }

    // The sample can end in the middle of a byte or after its separator.
    // Only the format suggestion may accept a prefix. Decoding stays strict.
    internal static bool IsHexSample(ReadOnlySpan<byte> body, bool clipped)
    {
        if (body.Length < 2 || !clipped && body.Length % 3 != 2) return false;
        for (int i = 0; i < body.Length; i++)
            if (i % 3 == 2 ? body[i] != ' ' : Digit(body[i]) < 0) return false;
        return true;
    }

    internal static bool TryHex(ReadOnlySpan<byte> body, out byte[]? bytes)
    {
        bytes = null;
        if (body.Length % 3 != 2) return false;
        var data = new byte[(body.Length + 1) / 3];
        for (int i = 0, p = 0; i < data.Length; i++, p += 3)
        {
            if (p != 0 && body[p - 1] != ' ') return false;
            int hi = Digit(body[p]), lo = Digit(body[p + 1]);
            if ((hi | lo) < 0) return false;
            data[i] = (byte)(hi * 16 + lo);
        }
        bytes = data;
        return true;
    }

    private static int Digit(int c) => c is >= '0' and <= '9' ? c - '0' :
        (c | 32) is >= 'a' and <= 'f' ? (c | 32) - 'a' + 10 : -1;
}

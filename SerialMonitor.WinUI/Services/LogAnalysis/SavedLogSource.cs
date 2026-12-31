using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal sealed record SavedLogSource(string Path, long Length, string Group, int Part, string Preview,
    bool SuggestRxHex, bool SuggestTxHex, ulong PreviewSignature, bool Continues = false)
{
    internal string Name => System.IO.Path.GetFileName(Path);

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan | FileOptions.Asynchronous);

    // Only the analysis worker owns the stream. Preserve the sequential
    // parser's single buffer while letting Windows cancel an in-flight read.
    internal static void ReadBlock(FileStream stream, Memory<byte> block, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var read = stream.ReadExactlyAsync(block, token);
        if (!read.IsCompletedSuccessfully) read.AsTask().GetAwaiter().GetResult();
    }

    // Only join selected, consecutively numbered segments. Never discover or
    // read additional files just because they have a similar name.
    internal static SavedLogSource[] Inspect(IEnumerable<string> paths, CancellationToken token)
    {
        var sample = new byte[SavedLog.Chunk];
        var files = new List<SavedLogSource>();
        foreach (var path in paths.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            using var file = Open(path);
            long length = file.Length;
            int bytes = (int)Math.Min(length, sample.Length);
            ReadBlock(file, sample.AsMemory(0, bytes), token);
            var data = sample.AsSpan(0, bytes);
            if (data.StartsWith(Encoding.UTF8.Preamble)) data = data[3..];
            int rx = 0, tx = 0, hexRx = 0, hexTx = 0;
            string? preview = null;
            foreach (var range in data.Split((byte)10))
            {
                var row = data[range];
                if (row.EndsWith("\r"u8)) row = row[..^1];
                if (!SavedRecord.TryHeader(row, out _, out var direction, out _, out var start)) continue;
                preview ??= Encoding.UTF8.GetString(row[..Math.Min(row.Length, 180)]);
                bool clipped = bytes < length && range.End.GetOffset(data.Length) == data.Length;
                if (clipped && row.Length - start < 2) continue;
                if (direction == Models.LogDirection.Rx && row.Length > start) { rx++; if (SavedRecord.IsHexSample(row[start..], clipped)) hexRx++; }
                if (direction == Models.LogDirection.Tx) { tx++; if (SavedRecord.IsHexSample(row[start..], clipped)) hexTx++; }
                if (rx + tx >= 64) break;
            }
            if (preview is null) throw new InvalidDataException(System.IO.Path.GetFileName(path));

            files.Add(new(path, length, path, 0, preview, rx > 0 && rx == hexRx, tx > 0 && tx == hexTx,
                SavedLog.Signature(sample.AsSpan(0, bytes))));
        }
        var selected = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var path = files[i].Path;
            var extension = System.IO.Path.GetExtension(path);
            var stem = path[..^extension.Length];
            var suffix = Regex.Match(stem, @"_([0-9]{3,})\z", RegexOptions.CultureInvariant);
            if (!suffix.Success || !int.TryParse(suffix.Groups[1].Value, out int part) || part <= 0) continue;
            string root = stem[..suffix.Index];
            // A user-specified name can itself end in a date or serial number.
            // A chosen base outranks the guess from a three-digit suffix.
            if (selected.Contains(stem + "_001" + extension)) continue;
            var digits = suffix.Groups[1].Value;
            if (digits.Length > 3 && digits[0] == '0') continue;
            // Numbering grows beyond _999. Do not require the previous file
            // to be selected, but avoid joining independent dated captures.
            if (DateOnly.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                TimeOnly.TryParseExact(digits, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
            files[i] = files[i] with { Group = root + extension, Part = part };
        }
        var sorted = files.OrderBy(f => f.Group, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Part).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            var prev = sorted[i - 1];
            if (string.Equals(prev.Group, sorted[i].Group, StringComparison.OrdinalIgnoreCase) &&
                prev.Part + 1 == sorted[i].Part)
                sorted[i] = sorted[i] with { Continues = true };
        }
        token.ThrowIfCancellationRequested();
        return sorted;
    }
}

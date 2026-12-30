using System.Text;
using System.Text.RegularExpressions;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal sealed record SavedLogSource(string Path, long Length, string Group, int Part, string Preview,
    bool SuggestRxHex, bool SuggestTxHex, bool Continues = false)
{
    internal string Name => System.IO.Path.GetFileName(Path);

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    // Only join selected, consecutively numbered segments. Never discover or
    // read additional files just because they have a similar name.
    internal static SavedLogSource[] Inspect(IEnumerable<string> paths, CancellationToken token)
    {
        var sample = new byte[128 * 1024];
        var files = new List<SavedLogSource>();
        foreach (var path in paths.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            using var file = Open(path);
            long length = file.Length;
            int bytes = file.ReadAtLeast(sample, (int)Math.Min(length, sample.Length));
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
                if (direction == Models.LogDirection.Rx && row.Length > start) { rx++; if (SavedRecord.TryHex(row[start..], out _)) hexRx++; }
                if (direction == Models.LogDirection.Tx) { tx++; if (SavedRecord.TryHex(row[start..], out _)) hexTx++; }
                if (rx + tx >= 64) break;
            }
            if (preview is null) throw new InvalidDataException(System.IO.Path.GetFileName(path));

            string stem = System.IO.Path.GetFileNameWithoutExtension(path);
            var part = Regex.Match(stem, @"_(\d{3,})$", RegexOptions.CultureInvariant);
            int number = 0;
            if (part.Success && int.TryParse(part.Groups[1].Value, out number) && number > 0)
                stem = stem[..part.Index];
            string group = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, stem + System.IO.Path.GetExtension(path));
            files.Add(new(path, length, group, number, preview, rx > 0 && rx == hexRx, tx > 0 && tx == hexTx));
        }
        var sorted = files.OrderBy(f => f.Group, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Part).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            var prev = sorted[i - 1];
            if (string.Equals(prev.Group, sorted[i].Group, StringComparison.OrdinalIgnoreCase) &&
                prev.Part + 1 == sorted[i].Part)
                sorted[i] = sorted[i] with { Continues = true };
        }
        return sorted;
    }
}

using System.Globalization;
using System.Text;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    internal readonly record struct XtermRow(long Id, long Time, string Text, bool HasEnding);

    // The dispatcher owns the mutable visible nodes. Freeze just their values
    // and string references before allowing live appends and recoloring again.
    internal XtermSnapshot CaptureXtermSnapshot()
    {
        FlushActivePartialRxLineToNodes();
        var rows = new XtermRow[_visibleLines.Count];
        var index = 0;
        foreach (var line in _visibleLines)
            rows[index++] = new(line.Id, line.Timestamp, line.DisplayText, line.HasLineEnding);
        return new(rows);
    }

    internal sealed class XtermSnapshot(XtermRow[] rows)
    {
        internal int Measure()
        {
            Span<char> digits = stackalloc char[20];
            var length = 0;
            foreach (var row in rows)
            {
                row.Id.TryFormat(digits, out var id, provider: CultureInfo.InvariantCulture);
                row.Time.TryFormat(digits, out var time, provider: CultureInfo.InvariantCulture);
                length += XtermLineIdentityOscPrefix.Length + id + 1 + time + XtermOscTerminator.Length
                    + row.Text.Length + (row.HasEnding ? Environment.NewLine.Length : 0);
            }
            return length;
        }

        internal IEnumerable<string> Chunks(int limit)
        {
            // BeginReplace must always have a matching commit, even at startup.
            if (rows.Length == 0) { yield return ""; yield break; }
            const int maxHeaderAndEnding = 64;
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, maxHeaderAndEnding);
            var builder = new StringBuilder(Math.Min(limit, 4096));
            foreach (var row in rows)
            {
                if (builder.Length > 0 && builder.Length + row.Text.Length + maxHeaderAndEnding > limit)
                {
                    yield return builder.ToString();
                    builder.Clear();
                }
                builder.Append(CultureInfo.InvariantCulture,
                    $"{XtermLineIdentityOscPrefix}{row.Id},{row.Time}{XtermOscTerminator}");
                var offset = 0;
                var ending = row.HasEnding ? Environment.NewLine : "";
                while (builder.Length + row.Text.Length - offset + ending.Length > limit)
                {
                    var count = Math.Min(limit - builder.Length, row.Text.Length - offset);
                    var end = offset + count;
                    if (count > 0 && end < row.Text.Length &&
                        (char.IsHighSurrogate(row.Text[end - 1]) ||
                         (row.Text[end - 1] == '\r' && row.Text[end] == '\n'))) count--;
                    builder.Append(row.Text, offset, count);
                    offset += count;
                    yield return builder.ToString();
                    builder.Clear();
                }
                builder.Append(row.Text, offset, row.Text.Length - offset).Append(ending);
            }
            if (builder.Length > 0) yield return builder.ToString();
        }
    }
}

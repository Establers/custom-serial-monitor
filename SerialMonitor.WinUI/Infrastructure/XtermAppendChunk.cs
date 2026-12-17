using System.Globalization;

namespace SerialMonitor.WinUI.Infrastructure;

internal readonly record struct XtermAppendChunk(string Text, int LineCount)
{
    public static IEnumerable<XtermAppendChunk> Split(string text, long? firstRetainedLineId, int maxLines, int maxChars)
    {
        // OSC 779 applies after the text has been parsed. It consumes characters,
        // not a row. Keep it in the same acknowledged write as the last row when possible.
        var marker = firstRetainedLineId is long id ? $"\u001b]779;{id.ToString(CultureInfo.InvariantCulture)}\a" : "";
        var start = 0;
        var end = 0;
        var rows = 0;
        while (end < text.Length)
        {
            var newline = text.IndexOf('\n', end);
            var next = newline < 0 ? text.Length : newline + 1;
            var reserve = next == text.Length ? marker.Length : 0;
            if (rows > 0 && (rows >= maxLines || next - start > maxChars - reserve))
            {
                yield return new(text[start..end], rows);
                start = end;
                rows = 0;
            }
            rows++;
            end = next;
        }

        // Preserve an indivisible long row. Only a marker that cannot fit
        // beside that row needs its own acknowledgement.
        if (rows > 0 && marker.Length > 0 && end - start > maxChars - marker.Length)
        {
            yield return new(text[start..], rows);
            start = end;
            rows = 0;
        }
        if (rows > 0 || marker.Length > 0)
            yield return new(text[start..] + marker, rows);
    }
}

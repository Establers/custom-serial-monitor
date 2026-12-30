using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Fold only a complete, space-separated byte dump. Counts are display text,
// never input to the matcher or a coordinate in the original line.
internal static class SearchBytePreview
{
    internal static SearchResultPreview? TryCreate(ReadOnlySpan<char> text, string? query,
        VisibleLogSearchOptions options, int hitCount, CancellationToken token)
    {
        if (hitCount < 4 || options.UseRegularExpression || query is not { Length: 2 } ||
            !char.IsAsciiHexDigit(query[0]) || !char.IsAsciiHexDigit(query[1]) ||
            options.Comparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase) ||
            text.Length % 3 != 2) return null;

        token.ThrowIfCancellationRequested();
        var segments = new List<EventTextSegment>();
        int length = 0, copyFrom = 0, matches = 0;
        var folded = false;
        for (var i = 0; i < text.Length;)
        {
            if (length > SearchResultPreview.MaximumLength) return null;
            var pair = text.Slice(i, 2);
            if (!char.IsAsciiHexDigit(pair[0]) || !char.IsAsciiHexDigit(pair[1]) ||
                (i > 0 && text[i - 1] != ' ')) return null;
            if (!pair.Equals(query, options.Comparison))
            {
                i += 3;
                length += 3;
                continue;
            }
            if (matches == 0 && i > 32) return null; // Prefer the normal window around a late hit.

            var next = i + 3;
            while (next < text.Length && text[next - 1] == ' ' && text.Slice(next, 2).SequenceEqual(pair))
            {
                if ((next & 0x3FF) == 0) token.ThrowIfCancellationRequested();
                next += 3;
            }
            var count = (next - i) / 3;
            if (count < 4) count = 1;
            if (copyFrom < i) segments.Add(new(text[copyFrom..i].ToString(), false));
            segments.Add(new(pair.ToString(), true));
            length += 3;
            if (count > 1)
            {
                var suffix = $" ×{count:N0}";
                segments.Add(new(suffix, false));
                length += suffix.Length;
                folded = true;
            }
            matches += count;
            i += count * 3;
            copyFrom = i - 1;
        }

        if (!folded || matches != hitCount || length - 1 > SearchResultPreview.MaximumLength) return null;
        if (copyFrom < text.Length) segments.Add(new(text[copyFrom..].ToString(), false));
        return new SearchResultPreview(string.Concat(segments.Select(s => s.Text)), segments);
    }
}

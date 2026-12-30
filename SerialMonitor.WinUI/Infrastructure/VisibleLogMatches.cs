using System.Collections;
using System.Text;

namespace SerialMonitor.WinUI.Infrastructure;

// Build on the search worker, publish once and keep random access for paging
// and binary search. Only the UI writer can retire a page after publication.
internal sealed class VisibleLogMatches : IReadOnlyList<VisibleLogMatchedLine>
{
    private const int PageSize = 1024;
    private const int MaxPageCharacters = 128 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly List<Page> _pages = new();
    private int _nextPage;

    private sealed record Contents(VisibleLogMatchedLine[] Rows, byte[]? Text = null, int[]? Offsets = null);

    private sealed class Page(int size)
    {
        // Page navigation can run concurrently on a worker. A reader always
        // holds one consistent set of rows, offsets and text.
        public volatile Contents Data = new(new VisibleLogMatchedLine[size]);
    }

    public int Count { get; private set; }
    public int Length => Count;

    // Binary searches must not decode the text of every intermediate archived row.
    public long FirstMatchIndex(int index) =>
        _pages[index / PageSize].Data.Rows[index % PageSize].FirstGlobalMatchIndex;

    public VisibleLogMatchedLine this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
            var data = _pages[index / PageSize].Data;
            var offset = index % PageSize;
            var row = data.Rows[offset];
            if (data.Text is null) return row;
            var offsets = data.Offsets!;
            return row with { FullText = StrictUtf8.GetString(data.Text, offsets[offset], offsets[offset + 1] - offsets[offset]) };
        }
    }

    internal void Add(in VisibleLogMatchedLine row)
    {
        var offset = Count % PageSize;
        if (offset == 0) _pages.Add(new Page(Count == 0 ? 16 : PageSize));
        var page = _pages[^1];
        var rows = page.Data.Rows;
        if (offset == rows.Length)
        {
            Array.Resize(ref rows, rows.Length * 2);
            page.Data = new Contents(rows);
        }
        rows[offset] = row;
        Count++;
    }

    // Preserve search results even when their original lines have scrolled
    // out. Bound the work per UI batch and never duplicate live display text.
    internal void CompactBefore(long firstRetainedId)
    {
        if (_nextPage >= _pages.Count) return;
        var page = _pages[_nextPage];
        var rows = page.Data.Rows;
        var length = Math.Min(PageSize, Count - _nextPage * PageSize);
        if (rows[length - 1].LineId >= firstRetainedId) return;
        _nextPage++;

        var characters = 0;
        for (var i = 0; i < length; i++)
        {
            characters += rows[i].FullText.Length;
            if (characters > MaxPageCharacters) return;
        }

        var offsets = new int[length + 1];
        try
        {
            for (var i = 0; i < length; i++)
                offsets[i + 1] = offsets[i] + StrictUtf8.GetByteCount(rows[i].FullText);
        }
        catch (EncoderFallbackException)
        {
            // Preserve unpaired UTF-16 surrogates exactly as received.
            return;
        }

        if (offsets[length] + offsets.Length * sizeof(int) >= characters * sizeof(char)) return;
        var text = new byte[offsets[length]];
        var metadata = new VisibleLogMatchedLine[length];
        for (var i = 0; i < length; i++)
        {
            StrictUtf8.GetBytes(rows[i].FullText, text.AsSpan(offsets[i]));
            metadata[i] = rows[i] with { FullText = string.Empty };
        }
        page.Data = new Contents(metadata, text, offsets);
    }

    public IEnumerator<VisibleLogMatchedLine> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

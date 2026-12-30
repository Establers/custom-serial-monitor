using System.Collections;
using System.Text;
using SerialMonitor.WinUI.Models;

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

    // Single matches without tabs need only the first position. Splitting
    // off optional columns also keeps both arrays below the large object
    // threshold, even on pages containing many repeated matches.
    private readonly record struct Row(long LineId, int VisibleLineIndex, string FullText,
        int PayloadStart, int MatchCount, int FirstOffset, int FirstLength,
        long FirstGlobalMatchIndex, LogDirection Direction, long Timestamp);

    private readonly record struct Details(int LastOffset, int LastLength,
        int FirstTabs, int FirstEndTabs, int LastTabs, int LastEndTabs,
        VisibleLogSearchCheckpoint[]? Checkpoints);

    private sealed record Contents(Row[] Rows, Details[]? Extra = null, byte[]? Text = null, int[]? Offsets = null);

    private sealed class Page(int size)
    {
        // Page navigation can run concurrently on a worker. A reader always
        // holds one consistent set of rows, offsets and text.
        public volatile Contents Data = new(new Row[size]);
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
            var extra = data.Extra is null ? default : data.Extra[offset];
            var text = row.FullText;
            if (data.Text is not null)
            {
                var offsets = data.Offsets!;
                text = StrictUtf8.GetString(data.Text, offsets[offset], offsets[offset + 1] - offsets[offset]);
            }
            return new(row.LineId, row.VisibleLineIndex, text, row.PayloadStart, row.MatchCount,
                row.FirstOffset, row.FirstLength,
                row.MatchCount == 1 ? row.FirstOffset : extra.LastOffset,
                row.MatchCount == 1 ? row.FirstLength : extra.LastLength,
                extra.FirstTabs, extra.FirstEndTabs, extra.LastTabs, extra.LastEndTabs,
                row.FirstGlobalMatchIndex, row.Direction, extra.Checkpoints, row.Timestamp);
        }
    }

    internal void Add(in VisibleLogMatchedLine row)
    {
        var offset = Count % PageSize;
        if (offset == 0) _pages.Add(new Page(Count == 0 ? 16 : PageSize));
        var page = _pages[^1];
        var data = page.Data;
        var rows = data.Rows;
        var extra = data.Extra;
        if (offset == rows.Length)
        {
            Array.Resize(ref rows, rows.Length * 2);
            if (extra is not null) Array.Resize(ref extra, rows.Length);
        }
        if (row.MatchCount > 1 || row.FirstTabsBeforeMatchEnd != 0)
        {
            extra ??= new Details[rows.Length];
            extra[offset] = new(row.LastPayloadOffset, row.LastMatchLength,
                row.FirstTabsBeforeMatch, row.FirstTabsBeforeMatchEnd, row.LastTabsBeforeMatch,
                row.LastTabsBeforeMatchEnd, row.OccurrenceCheckpoints);
        }
        rows[offset] = new(row.LineId, row.VisibleLineIndex, row.FullText, row.PayloadStart, row.MatchCount,
            row.FirstPayloadOffset, row.FirstMatchLength, row.FirstGlobalMatchIndex, row.Direction,
            row.TimestampUnixMillisecondsOrUnset);
        if (rows != data.Rows || extra != data.Extra) page.Data = new(rows, extra);
        Count++;
    }

    // Preserve search results even when their original lines have scrolled
    // out. Bound the work per UI batch and never duplicate live display text.
    internal void CompactBefore(long firstRetainedId)
    {
        if (_nextPage >= _pages.Count) return;
        var page = _pages[_nextPage];
        var data = page.Data;
        var rows = data.Rows;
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
        var metadata = new Row[length];
        for (var i = 0; i < length; i++)
        {
            StrictUtf8.GetBytes(rows[i].FullText, text.AsSpan(offsets[i]));
            metadata[i] = rows[i] with { FullText = string.Empty };
        }
        page.Data = new Contents(metadata, data.Extra, text, offsets);
    }

    public IEnumerator<VisibleLogMatchedLine> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

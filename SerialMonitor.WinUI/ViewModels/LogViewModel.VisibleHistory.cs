using System.Collections;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    internal bool MatchesHexSelection(long lineId, int start, string text)
    {
        // Consult only published text. A pointer release must not freeze or
        // materialize a growing RX line, nor capture the whole search history.
        if (lineId <= 0 || start < 0 || text is not { Length: >= 2 and <= 23 } || text.Length % 3 != 2 ||
            !_visibleLines.TryGetById(lineId, out var line) || !line.IsHexPayload ||
            start < line.PayloadStart || (start - line.PayloadStart) % 3 != 0 ||
            start > line.SearchText.Length - text.Length)
            return false;

        for (var i = 0; i < text.Length; i++)
            if (i % 3 == 2 ? text[i] != ' ' : !char.IsAsciiHexDigit(text[i])) return false;

        return line.SearchText.AsSpan(start, text.Length).SequenceEqual(text);
    }

    // The UI owns this FIFO. A search borrows complete pages and freezes the
    // open tail, instead of copying every visible string and ID on the UI thread.
    private sealed class VisibleHistory : IReadOnlyCollection<VisibleLine>
    {
        // Store rows inline. Each page remains below the large object heap
        // threshold and can be retired without retaining individual strings.
        private const int PageSize = 512;
        public sealed class Page
        {
            public VisibleLine[] Lines = new VisibleLine[PageSize];
            public int Start;
            public int End;
            public bool Shared;

            public ref VisibleLine Edit(int index)
            {
                if (Shared)
                {
                    Lines = (VisibleLine[])Lines.Clone();
                    Shared = false;
                }
                return ref Lines[index];
            }
        }

        // UI-only addresses follow a page through copy-on-write. Readers hold
        // the frozen array instead, so a late color match cannot change it.
        public readonly record struct Slot(Page Page, int Index, long Id)
        {
            public ref VisibleLine Edit() => ref Page.Edit(Index);
        }

        private readonly Queue<Page> _pages = new();
        private Page? _tail, _spare;
        private long _identityCharacters;
        public int Count { get; private set; }
        public ref readonly VisibleLine LastLine => ref _tail!.Lines[_tail.End - 1];
        public Slot Last => new(_tail!, _tail!.End - 1, LastLine.Id);

        public void Enqueue(in VisibleLine line)
        {
            if (_tail is null || _tail.End == PageSize)
            {
                _tail = _spare ?? new Page();
                _spare = null;
                _pages.Enqueue(_tail);
            }
            _tail.Lines[_tail.End++] = line;
            _identityCharacters += line.IdentityLength;
            Count++;
        }

        public bool TryPeek(out VisibleLine line)
        {
            if (_pages.TryPeek(out var head))
            {
                line = head.Lines[head.Start];
                return true;
            }
            line = default;
            return false;
        }

        public bool TryGetById(long id, out VisibleLine line)
        {
            // Filtering leaves gaps, but page ranges and IDs remain ordered.
            foreach (var page in _pages)
            {
                var low = page.Start;
                var high = page.End - 1;
                if (id < page.Lines[low].Id) break;
                if (id > page.Lines[high].Id) continue;
                while (low <= high)
                {
                    var middle = (low + high) / 2;
                    ref readonly var candidate = ref page.Lines[middle];
                    if (id == candidate.Id)
                    {
                        line = candidate;
                        return true;
                    }
                    if (id < candidate.Id) high = middle - 1;
                    else low = middle + 1;
                }
                break;
            }
            line = default;
            return false;
        }

        public bool TryDequeue(out VisibleLine line)
        {
            if (!TryPeek(out line)) return false;
            var head = _pages.Peek();
            head.Edit(head.Start) = default;
            head.Start++;
            _identityCharacters -= line.IdentityLength;
            Count--;
            if (head.Start == head.End)
            {
                _pages.Dequeue();
                head.Start = head.End = 0;
                _spare = head;
                if (Count == 0) _tail = null;
            }
            return true;
        }

        public void Clear()
        {
            _pages.Clear();
            _tail = _spare = null;
            _identityCharacters = 0;
            Count = 0;
        }

        public void TrimExcess() => _pages.TrimExcess();

        public IEnumerator<VisibleLine> GetEnumerator()
        {
            foreach (var page in _pages)
                for (var i = page.Start; i < page.End; i++) yield return page.Lines[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public IReadOnlyList<VisibleLogSearchLine> Capture()
        {
            if (_tail is null) return Array.Empty<VisibleLogSearchLine>();
            return new Snapshot(CapturePages(), _pages.Peek().Start, Count);
        }

        public XtermSnapshot CaptureDisplay(long displayCharacters)
        {
            if (_tail is null) return new(Array.Empty<XtermRow>(), 0);
            // Take ownership of the page references here, not when the
            // transfer worker begins enumerating them.
            return new(DisplayRows(CapturePages(), _pages.Peek().Start),
                checked((int)(displayCharacters + _identityCharacters)));
        }

        private static IEnumerable<XtermRow> DisplayRows(VisibleLine[][] pages, int start)
        {
            foreach (var page in pages)
            {
                for (var index = start; index < page.Length; index++)
                {
                    var line = page[index];
                    yield return new(line.Id, line.Timestamp, line.DisplayText, line.HasLineEnding);
                }
                start = 0;
            }
        }

        private VisibleLine[][] CapturePages()
        {
            var pages = new VisibleLine[_pages.Count][];
            var index = 0;
            foreach (var page in _pages)
            {
                // An open tail must not retain future arrivals. All writes to
                // full pages pass through Edit, including partial RX completion.
                if (page.End == PageSize)
                {
                    page.Shared = true;
                    pages[index++] = page.Lines;
                }
                else pages[index++] = page.Lines[..page.End];
            }
            return pages;
        }

        private static VisibleLogSearchLine Project(in VisibleLine line) =>
            new(line.Id, line.SearchText, line.PayloadStart, line.Direction, line.Timestamp);

        private sealed class Snapshot(VisibleLine[][] pages, int first, int count)
            : IReadOnlyList<VisibleLogSearchLine>
        {
            public int Count => count;

            public VisibleLogSearchLine this[int index]
            {
                get
                {
                    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count);
                    var offset = first + index;
                    return Project(pages[offset / PageSize][offset % PageSize]);
                }
            }

            public IEnumerator<VisibleLogSearchLine> GetEnumerator()
            {
                for (var i = 0; i < count; i++) yield return this[i];
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

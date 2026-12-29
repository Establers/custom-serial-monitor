using System.Collections;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    // The UI owns this FIFO. A search borrows complete pages and freezes the
    // open tail, instead of copying every visible string and ID on the UI thread.
    private sealed class VisibleHistory : IReadOnlyCollection<VisibleLine>
    {
        private const int PageSize = 1024;
        private sealed class Page
        {
            public VisibleLine[] Lines = new VisibleLine[PageSize];
            public int Start;
            public int End;
            public bool Shared;
            public long LastRxId;
        }

        private readonly Queue<Page> _pages = new();
        private Page? _tail;
        public int Count { get; private set; }

        public void Enqueue(VisibleLine line)
        {
            if (_tail is null || _tail.End == PageSize)
            {
                _tail = new Page();
                _pages.Enqueue(_tail);
            }
            _tail.Lines[_tail.End++] = line;
            if (line.Direction == LogDirection.Rx) _tail.LastRxId = line.Id;
            Count++;
        }

        public bool TryPeek(out VisibleLine line)
        {
            line = _pages.TryPeek(out var head) ? head.Lines[head.Start] : null!;
            return line is not null;
        }

        public bool TryDequeue(out VisibleLine line)
        {
            if (!TryPeek(out line)) return false;
            var head = _pages.Peek();
            if (head.Shared)
            {
                // Release references to expired rows without touching a reader.
                head.Lines = (VisibleLine[])head.Lines.Clone();
                head.Shared = false;
            }
            head.Lines[head.Start++] = null!;
            Count--;
            if (head.Start == head.End)
            {
                _pages.Dequeue();
                if (Count == 0) _tail = null;
            }
            return true;
        }

        public void Clear()
        {
            _pages.Clear();
            _tail = null;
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
            // Only the final row can still grow, even when it fills a page.
            // Recoloring earlier rows changes DisplayText, never SearchText.
            return new Snapshot(CapturePages(), _pages.Peek().Start, Count, Project(_tail.Lines[_tail.End - 1]));
        }

        public XtermSnapshot CaptureDisplay(long firstMutableId)
        {
            if (_tail is null) return new(Array.Empty<XtermRow>());
            // Take ownership of the page references here, not when the
            // transfer worker begins enumerating them.
            return new(DisplayRows(CapturePages(firstMutableId), _pages.Peek().Start));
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

        private VisibleLine[][] CapturePages(long? firstMutableId = null)
        {
            var pages = new VisibleLine[_pages.Count][];
            var index = 0;
            foreach (var page in _pages)
            {
                // An unfinished RX can span many TX-only pages. Neither TX,
                // markers nor system lines participate in later RX recoloring.
                if (firstMutableId is long first && page.LastRxId >= first)
                {
                    var copy = page.Lines[..page.End];
                    for (int i = page.End - 1; i >= page.Start && copy[i].Id >= first; i--)
                        if (copy[i].Direction == LogDirection.Rx) copy[i] = copy[i].Freeze();
                    pages[index++] = copy;
                }
                else if (page.End == PageSize)
                {
                    page.Shared = true;
                    pages[index++] = page.Lines;
                }
                else pages[index++] = page.Lines[..page.End];
            }
            return pages;
        }

        private static VisibleLogSearchLine Project(VisibleLine line) =>
            new(line.Id, line.SearchText, line.PayloadStart, line.Direction, line.Timestamp);

        private sealed class Snapshot(VisibleLine[][] pages, int first, int count, VisibleLogSearchLine last)
            : IReadOnlyList<VisibleLogSearchLine>
        {
            public int Count => count;

            public VisibleLogSearchLine this[int index]
            {
                get
                {
                    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count);
                    if (index == count - 1) return last;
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

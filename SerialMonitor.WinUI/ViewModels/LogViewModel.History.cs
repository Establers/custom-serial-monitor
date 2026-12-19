namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    // UI-owned FIFO. A contiguous Queue<RetainedLogLine> doubled by tens of
    // MiB on the UI thread even when the next append was just one short line.
    private sealed class RetainedHistory
    {
        private const int PageSize = 512;

        private sealed class Page
        {
            public RetainedLogLine[] Rows = new RetainedLogLine[PageSize];
            public int Start;
            public int End;
            public bool Shared;

            public ArraySegment<RetainedLogLine> Range => new(Rows, Start, End - Start);
        }

        private readonly Queue<Page> _pages = new();
        private Page? _tail;
        private Page? _spare;
        public int Count { get; private set; }

        public void Enqueue(RetainedLogLine line)
        {
            if (_tail is null || _tail.End == PageSize)
            {
                _tail = _spare ?? new Page();
                _spare = null;
                _pages.Enqueue(_tail);
            }

            _tail.Rows[_tail.End++] = line;
            Count++;
        }

        public bool TryPeek(out RetainedLogLine line)
        {
            if (_pages.TryPeek(out var head))
            {
                line = head.Rows[head.Start];
                return true;
            }
            line = default;
            return false;
        }

        public RetainedLogLine Dequeue()
        {
            var head = _pages.Peek();
            // A filter worker can still be reading this range. Detach once
            // before clearing slots, never keeping evicted payloads in the FIFO.
            if (head.Shared)
            {
                head.Rows = (RetainedLogLine[])head.Rows.Clone();
                head.Shared = false;
            }
            var removed = head.Rows[head.Start];
            head.Rows[head.Start++] = default;
            Count--;
            if (head.Start == head.End)
            {
                _pages.Dequeue();
                if (_pages.Count == 0) _tail = null;
                head.Start = head.End = 0;
                _spare = head;
            }
            return removed;
        }

        // Capture the lengths now, before yielding to the UI. Later appends
        // only write past the end of every captured range.
        public IEnumerable<RetainedLogLine> Capture()
        {
            var ranges = new ArraySegment<RetainedLogLine>[_pages.Count];
            var index = 0;
            foreach (var page in _pages)
            {
                page.Shared = true;
                ranges[index++] = page.Range;
            }
            return ReadSnapshot(ranges);
        }

        private static IEnumerable<RetainedLogLine> ReadSnapshot(ArraySegment<RetainedLogLine>[] ranges)
        {
            foreach (var range in ranges)
                foreach (var line in range)
                    yield return line;
        }

        // Synchronous UI reads can traverse each page by reference. Yielding
        // every large record here made exporting a million rows stall the UI.
        public IEnumerable<ArraySegment<RetainedLogLine>> LiveRanges()
        {
            foreach (var page in _pages)
                yield return page.Range;
        }

        public void Clear()
        {
            _pages.Clear();
            _tail = _spare = null;
            Count = 0;
        }

        public void TrimExcess()
        {
            _spare = null;
            _pages.TrimExcess();
        }
    }
}

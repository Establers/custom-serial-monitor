using System.Collections;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class LogViewModel
{
    // UI-owned FIFO. Exports share only immutable line references. Filtering
    // also needs the receipt-time state, including partial-line rule context.
    private sealed class RetainedHistory
    {
        private const int PageSize = 512;

        private readonly record struct Header(long LineId, LogRuleMatcher.CompiledHighlightRule[] HighlightRules,
            long PreviousRxPosition, LogRuleMatcher.CompiledHighlightRule? TerminalLineHighlight, long TerminalLineStart);

        // Ordinary complete lines need no suffixes or saved filter matches.
        private readonly record struct Context(string? Highlight, string? Filter, string? Regex, byte[]? Hex,
            bool ContinuesRxLine, bool FilterLineMatched, LogRuleMatcher.CompiledHighlightRule[]? FilterLineRules,
            LogRuleMatchMode FilterLineMode);

        public sealed class Page
        {
            private LogLine[] _lines = new LogLine[PageSize];
            private Header[] _headers = new Header[PageSize];
            private Context[]? _contexts;
            private bool _linesShared;
            private bool _metadataShared;
            public int Start { get; private set; }
            public int End { get; private set; }

            public void Append(in RetainedLogLine row)
            {
                var index = End++;
                _lines[index] = row.Line;
                _headers[index] = new(row.LineId, row.HighlightRules, row.PreviousRxPosition,
                    row.TerminalLineHighlight, row.TerminalLineStart);
                if (row.ContinuesRxLine || row.FilterLineMatched || row.HighlightPrefix.Length > 0 ||
                    row.FilterPrefix.Length > 0 || row.RegexPrefix.Length > 0 || row.HexPrefix is { Length: > 0 })
                {
                    _contexts ??= new Context[PageSize];
                    _contexts[index] = new(row.HighlightPrefix, row.FilterPrefix, row.RegexPrefix, row.HexPrefix,
                        row.ContinuesRxLine, row.FilterLineMatched, row.FilterLineRules, row.FilterLineMode);
                }
            }

            public (long LineId, LogLine Line) Source(int index) => (_headers[index].LineId, _lines[index]);

            public RetainedLogLine Get(int index)
            {
                ref readonly var header = ref _headers[index];
                var extra = _contexts is null ? default : _contexts[index];
                return new(header.LineId, _lines[index], header.HighlightRules, extra.Highlight ?? "",
                    extra.Filter ?? "", header.PreviousRxPosition, header.TerminalLineHighlight,
                    header.TerminalLineStart, extra.Regex ?? "", extra.ContinuesRxLine, extra.Hex,
                    extra.FilterLineMatched, extra.FilterLineRules, extra.FilterLineMode);
            }

            public LogLine[] CaptureLines()
            {
                // Copy the one open tail so it cannot retain later arrivals.
                if (End != PageSize) return _lines[..End];
                _linesShared = true;
                return _lines;
            }

            public Page CaptureForFilter()
            {
                _metadataShared = _linesShared = true;
                // Freeze the bounds and the array references. The UI can still
                // append beyond the saved end while the worker reads this view.
                return (Page)MemberwiseClone();
            }

            public void RemoveFirst()
            {
                if (_linesShared)
                {
                    _lines = (LogLine[])_lines.Clone();
                    _linesShared = false;
                }
                if (_metadataShared)
                {
                    _headers = (Header[])_headers.Clone();
                    if (_contexts is not null) _contexts = (Context[])_contexts.Clone();
                    _metadataShared = false;
                }
                _lines[Start] = null!;
                _headers[Start] = default;
                if (_contexts is not null) _contexts[Start] = default;
                Start++;
            }

            public void ResetEmpty()
            {
                Start = End = 0;
                _contexts = null;
            }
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
            _tail.Append(line);
            Count++;
        }

        public bool TryPeek(out RetainedLogLine line)
        {
            if (_pages.TryPeek(out var head))
            {
                line = head.Get(head.Start);
                return true;
            }
            line = default;
            return false;
        }

        public RetainedLogLine Dequeue()
        {
            var head = _pages.Peek();
            var removed = head.Get(head.Start);
            head.RemoveFirst();
            Count--;
            if (head.Start == head.End)
            {
                _pages.Dequeue();
                if (_pages.Count == 0) _tail = null;
                head.ResetEmpty();
                _spare = head;
            }
            return removed;
        }

        public IEnumerable<RetainedLogLine> Capture()
        {
            var pages = new Page[_pages.Count];
            var index = 0;
            foreach (var page in _pages) pages[index++] = page.CaptureForFilter();
            return ReadSnapshot(pages);
        }

        private static IEnumerable<RetainedLogLine> ReadSnapshot(Page[] pages)
        {
            foreach (var page in pages)
                for (var i = page.Start; i < page.End; i++)
                    yield return page.Get(i);
        }

        public IReadOnlyList<LogLine> CaptureLines()
        {
            if (Count == 0) return Array.Empty<LogLine>();
            var pages = new LogLine[_pages.Count][];
            var index = 0;
            foreach (var page in _pages) pages[index++] = page.CaptureLines();
            return new LineSnapshot(pages, _pages.Peek().Start, Count);
        }

        // All pages except the tail filled before the next page was enqueued.
        private sealed class LineSnapshot(LogLine[][] pages, int first, int count) : IReadOnlyList<LogLine>
        {
            public int Count => count;
            public LogLine this[int index]
            {
                get
                {
                    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)count);
                    var offset = first + index;
                    return pages[offset / PageSize][offset % PageSize];
                }
            }

            public IEnumerator<LogLine> GetEnumerator()
            {
                var start = first;
                foreach (var page in pages)
                {
                    for (var i = start; i < page.Length; i++) yield return page[i];
                    start = 0;
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public Queue<Page>.Enumerator GetEnumerator() => _pages.GetEnumerator();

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

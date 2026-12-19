using System.Text;
using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI;

// The TextBox only lays out a few screens. Offsets in the document and the
// TextBox both count UTF-16 units, including one CR per paragraph separator.
internal sealed class PlainTextDocument
{
    internal readonly record struct Window(int Row, int Start, string Text)
    {
        public int End => Start + Text.Length;
        public int Local(int offset) => Math.Clamp(offset - Start, 0, Text.Length);
    }

    internal readonly record struct Change(int Start, string Removed, string Inserted)
    {
        public int End => Start + Inserted.Length;
        public Change Inverse => new(Start, Inserted, Removed);
    }

    private const int MaxChanges = 256;
    private const int MaxHistoryChars = 2 * RemoteTextFile.MaxBytes;
    private readonly StringBuilder _text;
    private readonly List<int> _rows = [];
    private readonly List<Change> _history = [];
    private readonly bool _crlf;
    private int _bytes, _historyChars, _next;
    private string _saved;

    internal PlainTextDocument(string text, bool crlf, bool bom)
    {
        _crlf = crlf;
        _saved = text.Replace('\n', '\r');
        _text = new StringBuilder(_saved);
        _bytes = (bom ? 3 : 0) + Bytes(_saved);
        Index();
    }

    internal int Length => _text.Length;
    internal int Rows => _rows.Count;
    internal bool Dirty => !_text.Equals(_saved.AsSpan());
    internal bool CanUndo => _next > 0;
    internal bool CanRedo => _next < _history.Count;
    internal int Start(int row) => row >= Rows ? Length : _rows[row];
    internal int Row(int offset)
    {
        var index = _rows.BinarySearch(offset);
        return index >= 0 ? index : ~index - 1;
    }

    internal string Text(int start, int length) => _text.ToString(start, length);
    internal string Snapshot() => _text.ToString().Replace('\r', '\n');
    internal void Saved() => _saved = _text.ToString();

    internal Window Around(int top, int visible)
    {
        const int padding = 48;
        top = Math.Clamp(top, 0, Rows - 1);
        var first = Math.Max(0, top - padding);
        var bottom = Math.Min(Rows, top + visible);
        var after = Math.Min(Rows, bottom + padding);
        // Long lines should not cause a large layout just to prefetch margins.
        while (first < top && Start(top) - Start(first) > 8192) first++;
        while (after > bottom && Start(after) - Start(bottom) > 8192) after--;
        var start = Start(first);
        var end = after == Rows ? Length : Start(after) - 1;
        return new(first, start, Text(start, end - start));
    }

    private int Bytes(string text) => Encoding.UTF8.GetByteCount(text) + (_crlf ? text.AsSpan().Count('\r') : 0);

    private void Index()
    {
        _rows.Clear();
        _rows.Add(0);
        var offset = 0;
        foreach (var chunk in _text.GetChunks())
        {
            var span = chunk.Span;
            int end;
            while ((end = span.IndexOf('\r')) >= 0)
            {
                _rows.Add(offset += end + 1);
                span = span[(end + 1)..];
            }
            offset += span.Length;
        }
    }

    // Recover a local replacement, including IME composition changes. Matching
    // the selection first disambiguates adjacent equal characters and lines.
    internal Change Difference(Window view, string next, int start, int end)
    {
        var old = view.Text.AsSpan();
        var left = view.Local(start);
        var right = old.Length - view.Local(end);
        if (next.Length >= left + right && next.AsSpan().StartsWith(old[..left]) &&
            next.AsSpan().EndsWith(old[^right..]))
            return new(start, Text(start, end - start), next[left..^right]);

        left = old.CommonPrefixLength(next);
        right = 0;
        while (right < Math.Min(old.Length, next.Length) - left &&
            old[old.Length - right - 1] == next[next.Length - right - 1]) right++;
        // Keep surrogate pairs intact when counting the bytes of an edit.
        if (left > 0 && char.IsHighSurrogate(old[left - 1])) left--;
        if (right > 0 && char.IsLowSurrogate(old[^right])) right--;
        return new(view.Start + left, old[left..^right].ToString(), next[left..^right]);
    }

    internal bool Fits(Change edit) => _bytes - Bytes(edit.Removed) + Bytes(edit.Inserted) < RemoteTextFile.MaxBytes;

    internal void Apply(Change edit)
    {
        if (edit.Removed == edit.Inserted) return;
        while (_history.Count > _next) Forget(_history.Count - 1);
        _history.Add(edit);
        _historyChars += edit.Removed.Length + edit.Inserted.Length;
        while (_history.Count > MaxChanges || _historyChars > MaxHistoryChars) Forget(0);
        _next = _history.Count;
        Replace(edit);
    }

    internal Change? Step(bool redo)
    {
        if (redo ? !CanRedo : !CanUndo) return null;
        var edit = redo ? _history[_next++] : _history[--_next].Inverse;
        Replace(edit);
        return edit;
    }

    private void Forget(int index)
    {
        _historyChars -= _history[index].Removed.Length + _history[index].Inserted.Length;
        _history.RemoveAt(index);
    }

    private void Replace(Change edit)
    {
        _bytes += Bytes(edit.Inserted) - Bytes(edit.Removed);
        _text.Remove(edit.Start, edit.Removed.Length).Insert(edit.Start, edit.Inserted);
        Index();
    }
}

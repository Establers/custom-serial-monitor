using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

public sealed partial class PlainTextEditor
{
    private int _top;
    private int _visible = 48;
    private double? _windowOffset;
    // The TextBox exposes ordered bounds even when selection runs backwards.
    private bool _caretAtStart;
    private int SelectionCaret => _caretAtStart ? _start : _end;
    private int SelectionAnchor => _caretAtStart ? _end : _start;
    private bool SelectionClipped => _start < _view.Start || _end > _view.End;

    private void SelectionChanged()
    {
        if (_loading || _pending) return;
        var start = PlainText.SelectionStart + _view.Start;
        var end = start + PlainText.SelectionLength;
        if (end > _document.Length) return;
        if (start == _view.Start + _view.Local(_start) && end == _view.Start + _view.Local(_end)) return;
        _windowOffset = null;
        var anchor = SelectionAnchor;
        // An endpoint beyond the rendered rows stays anchored while the
        // opposite endpoint is extended using the keyboard or mouse.
        if (start == end || start > _view.Start || _start >= _view.Start) _start = start;
        if (start == end || end < _view.End || _end <= _view.End) _end = end;
        _caretAtStart = _start != _end && _end == anchor;
        Schedule();
    }

    private void SelectVisible()
    {
        var from = _view.Local(_start);
        PlainText.Select(from, _view.Local(_end) - from);
    }

    private void SetWindow(int top)
    {
        _windowOffset = null;
        _top = top;
        _view = _document.Around(top, _visible + 4);
        PlainText.Text = _view.Text;
        PlainText.ClearUndoRedoHistory();
        SelectVisible();
        Schedule();
    }

    private void ScrollToRow(int top, bool refresh = false)
    {
        if (_loading || _pending || _composing || _scroll is not { } scroll) return;
        top = Math.Clamp(top, 0, Math.Max(0, _document.Rows - _visible));
        _loading = true;
        try
        {
            var horizontal = scroll.HorizontalOffset;
            if (refresh || top < _view.Row || top + _visible > _document.Row(_view.End))
            {
                SetWindow(top);
                PlainText.UpdateLayout();
            }
            _top = top;
            var position = Math.Min(scroll.ScrollableHeight, Bounds(top).Y);
            _windowOffset = position;
            scroll.ChangeView(horizontal, position, null, true);
            Schedule();
        }
        finally { _loading = false; }
    }

    // Changing Text can deliver a late scroll-to-caret after layout. If the
    // caret was clipped to a window edge, undo that one automatic jump. Any
    // real input or new selection takes precedence over the remembered offset.
    private void Scrolled(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!_loading && _scroll is { } scroll && _windowOffset is double offset &&
            Math.Abs(scroll.VerticalOffset - offset) > 1)
        {
            _windowOffset = null;
            if (scroll.VerticalOffset == 0 || scroll.VerticalOffset == scroll.ScrollableHeight)
                scroll.ChangeView(null, offset, null, true);
        }
        Schedule();
    }

    private void Reveal(int start, int end, bool refresh = false, bool atStart = false)
    {
        (_start, _end) = (start, end);
        _caretAtStart = atStart;
        var cursor = SelectionCaret;
        var row = _document.Row(cursor);
        var top = row >= _top && row < _top + _visible ? _top : Math.Max(0, row - _visible / 2);
        if (refresh || cursor < _view.Start || cursor > _view.End || top != _top)
            ScrollToRow(top, refresh);
        _loading = true;
        try { SelectVisible(); }
        finally { _loading = false; }
        if (_scroll is not { } scroll) return;
        var rect = Bounds(row);
        var y = rect.Y - scroll.VerticalOffset;
        double? x = null;
        var offset = _view.Local(cursor);
        if (offset == 0 || _view.Text[offset - 1] == '\r') x = 0;
        else
        {
            var point = PlainText.GetRectFromCharacterIndex(offset - 1, true);
            if (point.X < scroll.HorizontalOffset || point.X >= scroll.HorizontalOffset + scroll.ViewportWidth - 16)
                x = Math.Max(0, point.X - scroll.ViewportWidth / 2);
        }
        scroll.ChangeView(x, y < 0 || y + rect.Height > scroll.ViewportHeight
            ? Math.Max(0, rect.Y - scroll.ViewportHeight / 2) : null, null, true);
        Schedule();
    }

    private Rect Bounds(int row)
    {
        var index = _document.Start(row) - _view.Start;
        if (index >= 0 && index < _view.Text.Length) return PlainText.GetRectFromCharacterIndex(index, false);
        // WinUI expects a character, not the insertion position beyond EOF.
        if (_view.Text.Length == 0) return new Rect(0, 0, 0, PlainText.FontSize * 1.2);
        var last = PlainText.GetRectFromCharacterIndex(_view.Text.Length - 1, false);
        return new Rect(0, last.Bottom, 0, last.Height);
    }

    private void Schedule()
    {
        if (_queued || _scroll is null) return;
        _queued = DispatcherQueue.TryEnqueue(RenderNumbers);
    }

    // Recycle just the visible labels and use actual text geometry, including
    // rows whose height changes due to font fallback or display scaling.
    private void RenderNumbers()
    {
        _queued = false;
        if (_loading || _pending || !IsLoaded || _scroll is not { } scroll || Numbers.ActualHeight <= 0 || Numbers.ActualWidth <= 8) return;
        var active = _document.Row(SelectionCaret);
        Position.Text = $"{_line} {active + 1}  ·  {_column} {SelectionCaret - _document.Start(active) + 1}";
        var viewport = new Rect(0, 0, Stripe.ActualWidth, Stripe.ActualHeight);
        if (Stripe.Clip?.Rect != viewport)
        {
            Numbers.Clip = new RectangleGeometry { Rect = viewport };
            Stripe.Clip = new RectangleGeometry { Rect = viewport };
        }
        var top = scroll.TransformToVisual(Numbers).TransformPoint(default).Y + PlainText.Padding.Top - scroll.VerticalOffset;
        var low = _view.Row;
        var last = _document.Row(_view.End);
        var high = last;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (Bounds(mid).Bottom <= scroll.VerticalOffset + 0.5) low = mid + 1;
            else high = mid;
        }
        _top = low;
        var used = 0;
        CurrentLine.Visibility = Visibility.Collapsed;
        for (var i = low; i <= last && used < 256; i++)
        {
            var bounds = Bounds(i);
            var y = bounds.Y + top;
            if (y > viewport.Height) break;
            if (used == Numbers.Children.Count)
                Numbers.Children.Add(new TextBlock { FontFamily = PlainText.FontFamily, FontSize = 13, TextAlignment = TextAlignment.Right });
            var label = (TextBlock)Numbers.Children[used++];
            label.Text = (i + 1).ToString();
            label.Width = Numbers.ActualWidth - 8;
            label.Opacity = i == active ? 1 : .72;
            label.Visibility = Visibility.Visible;
            Canvas.SetTop(label, y);
            if (i != active) continue;
            CurrentLine.Width = viewport.Width;
            CurrentLine.Height = bounds.Height;
            Canvas.SetTop(CurrentLine, y);
            CurrentLine.Visibility = Visibility.Visible;
        }
        _visible = Math.Max(1, used - 1);
        if (scroll.ScrollableHeight == 0)
            _visible = Math.Max(_visible, (int)(scroll.ViewportHeight / Math.Max(1, Bounds(low).Height)));
        Rows.ViewportSize = Rows.LargeChange = _visible;
        Rows.Maximum = Math.Max(0, _document.Rows - _visible);
        Rows.Value = Math.Min(_top, Rows.Maximum);
        Rows.Visibility = Rows.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_composing && (_view.Row > 0 && low - _view.Row < 10 ||
            _view.End < _document.Length && last - (low + used) < 10))
        {
            var target = _document.Around(low, _visible + 4);
            if (target.Start != _view.Start || target.End != _view.End)
                ScrollToRow(low, refresh: true);
        }
        for (; used < Numbers.Children.Count; used++) Numbers.Children[used].Visibility = Visibility.Collapsed;
    }
}

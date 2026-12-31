using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services.LogAnalysis;

namespace SerialMonitor.WinUI;

// ListView owns hit testing, selection and accessibility for the visible slots.
// ScrollBar owns the full logical range, even when its pixel height would exceed
// the precision of a WinUI scroll extent. Slots are reused while scrolling.
internal sealed class AnalysisScrollList
{
    private sealed class Slot : INotifyPropertyChanged
    {
        private object? _record;
        public object? Record
        {
            get => _record;
            set
            {
                if (ReferenceEquals(_record, value)) return;
                _record = value;
                PropertyChanged?.Invoke(this, new(nameof(Record)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    internal delegate Task<object[]> Reader(long first, int count, CancellationToken token);
    private readonly ListView _list;
    private readonly ScrollBar _bar;
    private readonly Action<long, int, long> _range;
    private readonly Action<string> _error;
    private readonly Action<object>? _prepare;
    private readonly DispatcherQueueTimer _frame;
    private readonly DispatcherQueueTimer _delay;
    private readonly Action _busyChanged;
    private Reader? _reader;
    private Slot[] _slots = [];
    private object[] _cache = [];
    private long _start, _total, _wanted, _selected = -1, _pendingSelection = -1;
    private int _visible = 1;
    private double _rowHeight, _wheel, _touch;
    private readonly PointerEventHandler _wheelHandler;
    private bool _changing, _suspended, _measurePending, _renderPending, _attached, _readPaused, _closed, _deferKeys;
    private Task _read = Task.CompletedTask;
    private CancellationTokenSource? _reading;
    private Task _cancellation = Task.CompletedTask;
    private long _loadingStart;
    private int _loadingCount;
    private const uint GetWheelScrollLines = 0x0068;
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);
    private readonly uint _wheelLines;
    internal long Top { get; private set; }
    internal bool Active => _reader != null;
    internal bool Changing => _changing;
    internal bool Slow { get; private set; }
    internal object? Selected { get; private set; }
    internal long SelectedRank => _selected;
    internal int ReadSize => Math.Max(LogViewport.InitialRead, _visible);
    internal LogViewport Bounds(long total) => new(total, _visible);
    private LogViewport View => Bounds(_total);

    internal AnalysisScrollList(ListView list, ScrollBar bar, double rowHeight, Action<long, int, long> range,
        Action<string> error, Action busyChanged, Action<object>? prepare = null)
    {
        _list = list;
        _wheelLines = SystemParametersInfo(GetWheelScrollLines, 0, out var lines, 0) ? lines : 3;
        _bar = bar;
        _rowHeight = rowHeight;
        _range = range;
        _error = error;
        _prepare = prepare;
        _busyChanged = busyChanged;
        _frame = list.DispatcherQueue.CreateTimer();
        _frame.IsRepeating = false;
        _frame.Interval = TimeSpan.FromMilliseconds(8);
        _frame.Tick += FrameTick;
        _delay = list.DispatcherQueue.CreateTimer();
        _delay.IsRepeating = false;
        _delay.Interval = TimeSpan.FromMilliseconds(300);
        _delay.Tick += SlowTick;
        _bar.ValueChanged += ThumbChanged;
        _list.SizeChanged += SizeChanged;
        _list.Loaded += Loaded;
        _wheelHandler = Wheel;
        _list.AddHandler(UIElement.PointerWheelChangedEvent, _wheelHandler, true);
        _list.PreviewKeyDown += KeyDown;
        _list.ManipulationDelta += Pan;
    }

    private void Loaded(object sender, RoutedEventArgs args) => Measure();
    private void SizeChanged(object sender, SizeChangedEventArgs args) => Measure();
    private void FrameTick(DispatcherQueueTimer sender, object args) => Paint();

    private void ThumbChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!_changing && Active) Move(View.FromThumb(args.NewValue));
    }

    private void SlowTick(DispatcherQueueTimer sender, object args)
    {
        if (_reading == null || _suspended || !Active) return;
        Slow = true;
        _busyChanged();
    }

    internal void Bind(long total, long start, object[] items, int selectedIndex, Reader reader,
        long savedRank = -1, object? savedItem = null)
    {
        if (_closed) return;
        _changing = true;
        try
        {
            _readPaused = false;
            _reader = reader;
            _total = total;
            _start = start;
            _cache = items;
            _wheel = _touch = 0;
            _pendingSelection = -1;
            bool restore = savedItem != null && savedRank >= 0 && savedRank < total;
            Selected = restore ? savedItem : selectedIndex < 0 ? null : items[selectedIndex];
            _selected = restore ? savedRank : selectedIndex < 0 ? -1 : start + selectedIndex;
            ScrollViewer.SetVerticalScrollMode(_list, ScrollMode.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.ManipulationMode = ManipulationModes.TranslateY | ManipulationModes.TranslateInertia;
            MeasureHeight();
            _wanted = Top = View.Clamp(start);
            if (!restore && _selected >= 0) _wanted = Top = View.Reveal(Top, _selected);
            Render(Top);
        }
        finally { _changing = false; }
        QueueMeasure();
    }

    internal void Unbind()
    {
        if (!Active) return;
        _changing = true;
        try
        {
            _reader = null;
            _attached = false;
            _cache = [];
            _slots = [];
            _list.ItemsSource = null;
            _list.ManipulationMode = ManipulationModes.System;
            ScrollViewer.SetVerticalScrollMode(_list, ScrollMode.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
            _bar.Visibility = Visibility.Collapsed;
            _total = Top = _wanted = 0;
            _selected = _pendingSelection = -1;
            Selected = null;
        }
        finally { _changing = false; }
    }

    internal void Extend(long total)
    {
        if (!Active || total <= _total) return;
        _total = total;
        SyncBar();
        _range(Top, View.Length(Top), _total);
        if (_slots.Length < _visible) Schedule();
    }

    // A cancelled initial pass exposes its committed prefix but must not
    // implicitly issue a new read as progress controls collapse or resize.
    internal void Freeze(long total)
    {
        _readPaused = true;
        _total = total;
        _frame.Stop();
        _renderPending = false;
        SyncBar();
        _range(Top, _slots.Length, _total);
    }

    internal void SelectCurrent()
    {
        if (!Active || _changing || _list.SelectedItem is not Slot slot) return;
        Selected = slot.Record;
        _pendingSelection = -1;
        _selected = Top + _list.SelectedIndex;
        _range(Top, _slots.Length, _total);
    }

    internal void Repaint()
    {
        if (!Active) return;
        _attached = false;
        Schedule();
    }

    private void MeasureHeight()
    {
        if (_list.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 } item)
            _rowHeight = item.ActualHeight;
        var padding = _list.Padding;
        double height = _list.ActualHeight - padding.Top - padding.Bottom;
        if (height > 0) _visible = Math.Clamp((int)Math.Floor((height + .01) / _rowHeight), 1, 1024);
    }

    private void Measure()
    {
        if (!Active || _changing) return;
        int before = _visible;
        MeasureHeight();
        if (before == _visible) return;
        _wanted = View.Resize(Top, _wanted, _selected, _pendingSelection, before);
        SyncBar();
        Schedule();
    }

    private void QueueMeasure()
    {
        if (_measurePending) return;
        _measurePending = _list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _measurePending = false;
            Measure();
        });
    }

    private void SyncBar()
    {
        bool before = _changing;
        _changing = true;
        try
        {
            _bar.Visibility = View.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
            _bar.Maximum = View.Maximum;
            _bar.ViewportSize = _visible;
            _bar.LargeChange = Math.Max(1, _visible - 1);
            if (_bar.Value != _wanted) _bar.Value = _wanted;
        }
        finally { _changing = before; }
    }

    private void Wheel(object sender, PointerRoutedEventArgs args)
    {
        if (!Active || _suspended) return;
        var properties = args.GetCurrentPoint(_list).Properties;
        if (properties.IsHorizontalMouseWheel) return;
        args.Handled = true;
        var lines = _wheelLines == uint.MaxValue ? Math.Max(1, _visible - 1) : (double)_wheelLines;
        _wheel -= properties.MouseWheelDelta * lines / 120d;
        int delta = (int)_wheel;
        _wheel -= delta;
        if (delta != 0) Move(_wanted + delta);
    }

    private void Pan(object sender, ManipulationDeltaRoutedEventArgs args)
    {
        if (!Active || _suspended) return;
        _touch -= args.Delta.Translation.Y / _rowHeight;
        int delta = (int)_touch;
        _touch -= delta;
        if (delta != 0) Move(_wanted + delta);
        args.Handled = true;
    }

    private void KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!Active || _total == 0 || args.Handled ||
            !AppShortcuts.Matches(AppShortcutAction.TextNavigation, args.Key)) return;
        if (_suspended && !_deferKeys) { args.Handled = true; return; }
        long at = _pendingSelection >= 0 ? _pendingSelection : _selected;
        if (at < _wanted || at - _wanted >= _visible) at = _wanted;
        int step = Math.Max(1, _visible - 1);
        long next = SavedCommandShortcut.GetSingleKeyText(args.Key) switch
        {
            "Home" => 0,
            "End" => _total - 1,
            "PageUp" => Math.Max(0, at - step),
            "PageDown" => Math.Min(_total - 1, at + step),
            "Up" => Math.Max(0, at - 1),
            "Down" => Math.Min(_total - 1, at + 1),
            _ => -1
        };
        if (next < 0) return;
        args.Handled = true;
        if (_deferKeys)
        {
            _pendingSelection = next;
            _wanted = View.Reveal(_wanted, next);
            _renderPending = true;
            return;
        }
        Move(View.Reveal(_wanted, next), next);
    }

    internal void Move(long top, long selection = -1)
    {
        if (!Active || _suspended) return;
        _readPaused = false;
        _wanted = View.Clamp(top);
        _pendingSelection = selection;
        SyncBar();
        // A normal read is allowed to finish. Canceling every 8 ms during a
        // drag can prevent even a single window from reaching the display.
        if (Slow && _reading != null && !View.Covers(_wanted, _loadingStart, _loadingCount)) CancelRead();
        Schedule();
    }

    private void Schedule()
    {
        _renderPending = true;
        if (Active && !_suspended && !_frame.IsRunning) _frame.Start();
    }

    private void Render(long top)
    {
        int n = View.Length(top);
        if (!View.Covers(top, _start, _cache.Length))
        {
            // A large resize during binding can require a wider cache.
            // Never leave rows from the previous data source interactive.
            _list.ItemsSource = null;
            _attached = false;
            SyncBar();
            Schedule();
            return;
        }
        int first = (int)(top - _start);
        bool replace = _slots.Length != n || !_attached;
        if (replace) _slots = Enumerable.Range(0, n).Select(_ => new Slot()).ToArray();
        for (int i = 0; i < n; i++)
        {
            var item = _cache[first + i];
            _prepare?.Invoke(item);
            _slots[i].Record = item;
        }
        if (replace) { _list.ItemsSource = _slots; _attached = true; }
        Top = top;
        _list.SelectedIndex = _selected >= Top && _selected - Top < n ? (int)(_selected - Top) : -1;
        SyncBar();
        _range(Top, n, _total);
        if (replace) QueueMeasure();
    }

    private void Present(long top)
    {
        _changing = true;
        try { Render(top); }
        finally { _changing = false; }
        if (top == _wanted && _pendingSelection >= Top && _pendingSelection - Top < _slots.Length)
        {
            int index = (int)(_pendingSelection - Top);
            _pendingSelection = -1;
            _list.SelectedIndex = index;
        }
    }

    private void Paint()
    {
        if (_suspended || !Active) return;
        _renderPending = false;
        try
        {
            _wanted = View.Clamp(_wanted);
            bool hit = View.Covers(_wanted, _start, _cache.Length);
            if (hit) Present(_wanted);
            // Hiding progress can add another row. Repaint from cache, but
            // don't let layout restart a stopped or failed read at the edge.
            if (_suspended || _readPaused) return;
            if (_reading != null)
            {
                _renderPending |= !hit;
                return;
            }
            if (hit && !View.NearEdge(Top, _start, _cache.Length)) return;
            // Seek straight to the visible records on long jumps. Adjacent
            // movement still uses the larger read-ahead window.
            bool distant = !hit && Math.Abs(_wanted - Top) >= _visible;
            var (start, count) = distant ? (_wanted, View.Length(_wanted)) : View.Window(_wanted);
            _loadingStart = start;
            _loadingCount = count;
            _reading = new();
            _cancellation = Task.CompletedTask;
            _delay.Start();
            _read = FetchAsync(_reader!, _wanted, start, count, _reading);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task FetchAsync(Reader reader, long requested, long start, int count, CancellationTokenSource read)
    {
        try
        {
            var rows = await reader(start, count, read.Token);
            if (_suspended || read.IsCancellationRequested || !ReferenceEquals(reader, _reader)) return;
            if (rows.Length != count) throw new EndOfStreamException();
            var top = View.Presentation(Top, _wanted, requested, start, count);
            if (top.HasValue)
            {
                _cache = rows;
                _start = start;
                // Already on the dispatcher. Waiting for another timer tick
                // here used to lose every frame of a sustained thumb drag.
                _frame.Stop();
                _renderPending = false;
                Present(top.Value);
            }
            if (Top != _wanted || _pendingSelection >= 0 || _slots.Length != View.Length(_wanted)) Schedule();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!read.IsCancellationRequested)
            {
                // An obsolete, unreadable split must not reset the new jump.
                if (requested != _wanted && !View.Covers(_wanted, start, count))
                {
                    _error(ex.Message);
                    Schedule();
                }
                else Fail(ex);
            }
        }
        finally
        {
            try { await _cancellation; }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Analysis.Scroll.Cancel", ex); }
            _reading = null;
            read.Dispose();
            _delay.Stop();
            if (Slow) { Slow = false; _busyChanged(); }
            if (!_suspended && _renderPending) Schedule();
        }
    }

    private void Fail(Exception error)
    {
        _readPaused = true;
        ResetTarget();
        _error(error.Message);
    }

    private void CancelRead()
    {
        if (_reading is { IsCancellationRequested: false } read) _cancellation = read.CancelAsync();
    }

    internal void CancelScroll()
    {
        _readPaused = true;
        ResetTarget();
        CancelRead();
    }

    private void ResetTarget()
    {
        _frame.Stop();
        _renderPending = false;
        _wanted = View.Clamp(Top);
        _pendingSelection = -1;
        SyncBar();
    }

    internal void CancelDeferredSelection()
    {
        if (!_deferKeys) return;
        _deferKeys = false;
        ResetTarget();
    }

    internal Task Suspend(bool deferKeys = false)
    {
        _deferKeys = deferKeys;
        _suspended = true;
        _bar.IsEnabled = false;
        ResetTarget();
        CancelRead();
        return _read;
    }

    internal void Resume()
    {
        if (_closed) return;
        _deferKeys = false;
        _suspended = false;
        _bar.IsEnabled = true;
        if (Active && (!_attached || _renderPending || _wanted != Top || _slots.Length != View.Length(Top))) Schedule();
    }

    internal Task Close()
    {
        _closed = true;
        var pending = Suspend();
        _delay.Stop();
        _frame.Tick -= FrameTick;
        _delay.Tick -= SlowTick;
        _bar.ValueChanged -= ThumbChanged;
        _list.SizeChanged -= SizeChanged;
        _list.Loaded -= Loaded;
        _list.RemoveHandler(UIElement.PointerWheelChangedEvent, _wheelHandler);
        _list.PreviewKeyDown -= KeyDown;
        _list.ManipulationDelta -= Pan;
        Unbind();
        return pending;
    }
}

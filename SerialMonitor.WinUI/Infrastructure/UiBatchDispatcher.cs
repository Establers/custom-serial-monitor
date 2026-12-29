using Microsoft.UI.Dispatching;

namespace SerialMonitor.WinUI.Infrastructure;

internal readonly record struct UiBatchLimits(int Normal, int Maximum, int CatchUpThreshold)
{
    public bool CanWake(int pending, int deferred, bool background, bool underPressure) =>
        !background && !underPressure && deferred == 0 && pending > 0 && pending <= Normal;

    // Any spill from the previous tick takes priority over reducing refreshes.
    public bool Coalesce(int pending, int deferred, bool underPressure) =>
        underPressure && deferred == 0 && pending < Maximum;

    public int ForPending(int pending, int deferred)
    {
        if (CatchUpThreshold <= 0) return Normal;

        // Spread a burst across two ticks. Include the previous tick's remainder
        // so a quiet tail isn't repeatedly halved. The cost budget still applies.
        var share = pending >= CatchUpThreshold ? pending / 2 + pending % 2 : 0;
        return Math.Clamp(Math.Max(share, deferred), Normal, Maximum);
    }
}

public sealed class UiBatchDispatcher<T> : IDisposable
{
    private const int EmptyTicksBeforeIdle = 8;
    private readonly MemoryBoundedQueue<T> _queue;
    private readonly DispatcherQueueTimer _timer;
    private readonly TimeSpan _activeInterval;
    private readonly TimeSpan _idleInterval;
    private int _ticksUntilIdle;
    private readonly Action<IReadOnlyList<T>> _onBatch;
    private readonly Action<IEnumerable<T>>? _onStream;
    private readonly UiBatchSlice<T>? _slice;
    private readonly UiBatchWakeup? _wakeup;
    private volatile bool _background;
    private bool _draining;
    private readonly int _maxPendingItems;
    private readonly UiBatchLimits _limits;
    private int _deferred;
    private readonly bool _dropOldestWhenFull;
    private readonly long _maxBatchCost;
    private readonly Func<T, long>? _getItemCost;
    private readonly SemaphoreSlim? _pendingSlots;
    private readonly List<T> _batch = new();
    private int _isPaused;
    private long _flushCount;
    private int _maxBatchSize;
    private bool _disposed;

    // For synchronous, one-pass consumers only. No prefetch or slot release
    // while formatting, so an expired slice leaves the original FIFO intact.
    internal UiBatchDispatcher(
        DispatcherQueue dispatcherQueue, TimeSpan interval, Action<IEnumerable<T>> onBatch,
        TimeSpan workBudget, int maxPendingItems, int maxItemsPerTick, int catchUpMaxItemsPerTick,
        int catchUpPendingThreshold, long maxBatchCost, Func<T, long> getItemCost,
        long maxPendingBytes, Func<T, long> getRetainedBytes, TimeSpan idleInterval)
        : this(dispatcherQueue, interval, onBatch, maxPendingItems, maxItemsPerTick, true,
            catchUpMaxItemsPerTick, catchUpPendingThreshold, maxBatchCost, getItemCost,
            maxPendingBytes, getRetainedBytes, idleInterval)
    {
        _onStream = onBatch;
        _slice = new(_queue, workBudget, maxBatchCost, getItemCost, TimeProvider.System);
        _wakeup = new(interval, TimeProvider.System,
            action => dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => action()),
            CanDrainEarly, DrainBatch);
    }

    internal bool IsBackground { get => _background; set => _background = value; }
    internal UiResponsivenessMonitor? Monitor { get; set; }
    internal long PressureBatchCount { get; private set; }

    internal void RequestEarlyDrain() => _wakeup?.Request();

    // Called on the observer thread as well as the UI thread. Never touch
    // controls here. Bursts and work deferred by the time/size budget keep
    // their existing timer cadence.
    private bool CanDrainEarly() =>
        !Volatile.Read(ref _disposed) && !IsPaused &&
        _limits.CanWake(PendingItemCount, Volatile.Read(ref _deferred), IsBackground, Monitor?.UnderPressure == true);

    public UiBatchDispatcher(
        DispatcherQueue dispatcherQueue,
        TimeSpan interval,
        Action<IReadOnlyList<T>> onBatch,
        int maxPendingItems = 10_000,
        int maxItemsPerTick = 0,
        bool dropOldestWhenFull = true,
        int catchUpMaxItemsPerTick = 0,
        int catchUpPendingThreshold = 0,
        long maxBatchCost = 0,
        Func<T, long>? getItemCost = null,
        long maxPendingBytes = 0,
        Func<T, long>? getRetainedBytes = null,
        TimeSpan? idleInterval = null)
    {
        _onBatch = onBatch;
        _maxBatchCost = maxBatchCost;
        _getItemCost = getItemCost;
        _maxPendingItems = maxPendingItems <= 0 ? 1 : maxPendingItems;
        _queue = new MemoryBoundedQueue<T>(_maxPendingItems, maxPendingBytes, getRetainedBytes ?? (_ => 0));
        var normal = maxItemsPerTick <= 0 ? int.MaxValue : maxItemsPerTick;
        _limits = new(normal, Math.Max(normal, catchUpMaxItemsPerTick), catchUpPendingThreshold);
        _dropOldestWhenFull = dropOldestWhenFull;
        if (!_dropOldestWhenFull)
        {
            _pendingSlots = new SemaphoreSlim(_maxPendingItems, _maxPendingItems);
        }
        _timer = dispatcherQueue.CreateTimer();
        _activeInterval = interval;
        _idleInterval = idleInterval ?? interval;
        _timer.Interval = _idleInterval;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public bool IsPaused
    {
        get => Volatile.Read(ref _isPaused) != 0;
        set => Volatile.Write(ref _isPaused, value ? 1 : 0);
    }

    public int PendingItemCount => _queue.Count;

    public int MaxItemsPerTick => _limits.Normal == int.MaxValue ? 0 : _limits.Normal;

    public long FlushCount => Interlocked.Read(ref _flushCount);

    public int MaxBatchSize => Volatile.Read(ref _maxBatchSize);

    public int Post(T item)
    {
        if (Volatile.Read(ref _disposed))
        {
            return 1;
        }

        if (!_dropOldestWhenFull)
        {
            throw new InvalidOperationException("Use PostAsync for a lossless UI dispatcher.");
        }

        return _queue.EnqueueDroppingOldest(item);
    }

    public async ValueTask PostAsync(T item, CancellationToken cancellationToken = default)
    {
        if (_dropOldestWhenFull)
        {
            Post(item);
            return;
        }

        var pendingSlots = _pendingSlots
            ?? throw new InvalidOperationException("Lossless dispatcher slots are not initialized.");
        await pendingSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed))
        {
            pendingSlots.Release();
            throw new ObjectDisposedException(nameof(UiBatchDispatcher<T>));
        }

        _queue.Enqueue(item);
    }

    public int ClearPending()
    {
        _deferred = 0;
        var cleared = 0;
        while (_queue.TryDequeue(out _))
        {
            _pendingSlots?.Release();
            cleared++;
        }

        return cleared;
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        _wakeup?.Stop();
        _timer.Stop();
        _timer.Tick -= OnTick;
        ClearPending();
    }

    private void OnTick(DispatcherQueueTimer sender, object args) =>
        RuntimeDiagnostics.RunTimerTick(this, static owner => owner.DrainBatch());

    private void DrainBatch()
    {
        // Both callbacks execute on the UI thread. A nested message loop
        // must not re-enter a slice or mutate a batch still being consumed.
        if (_draining || Volatile.Read(ref _disposed)) return;
        _draining = true;
        try { DrainReadyItems(); }
        finally { _draining = false; }
    }

    private void DrainReadyItems()
    {
        var pendingCount = IsPaused ? 0 : PendingItemCount;
        var reduce = _slice is not null && _limits.Coalesce(pendingCount, _deferred, Monitor?.UnderPressure == true);
        var combine = IsBackground || reduce;
        // Hidden tabs can combine a whole burst. Keep the fast timer when
        // either the time or character limit left work for the next tick.
        if (pendingCount == 0 || _limits.Coalesce(pendingCount, _deferred, combine))
        {
            if (_ticksUntilIdle > 0 && --_ticksUntilIdle == 0) _timer.Interval = _idleInterval;
            if (pendingCount == 0)
            {
                _deferred = 0;
                return;
            }
        }
        else if (_activeInterval != _idleInterval)
        {
            if (_ticksUntilIdle == 0) _timer.Interval = _activeInterval;
            _ticksUntilIdle = EmptyTicksBeforeIdle;
        }
        var batchLimit = combine ? _limits.Maximum : _limits.ForPending(pendingCount, _deferred);
        if (_slice is not null)
        {
            _onStream!(_slice.Read(batchLimit, reduce));
            _deferred = Math.Max(0, pendingCount - _slice.Count);
            if (_slice.Count > 0)
            {
                _wakeup?.Drained();
                if (reduce) PressureBatchCount++;
                Interlocked.Increment(ref _flushCount);
                UpdateMaxBatchSize(_slice.Count);
            }
            return;
        }

        _batch.Clear();
        var budget = new UiBatchCostBudget(_maxBatchCost);
        while (_batch.Count < batchLimit && budget.HasRoom && _queue.TryDequeue(out var item))
        {
            _pendingSlots?.Release();
            _batch.Add(item);
            budget.Add(_getItemCost?.Invoke(item) ?? 1);
        }

        _deferred = Math.Max(0, pendingCount - _batch.Count);
        if (_batch.Count > 0)
        {
            Interlocked.Increment(ref _flushCount);
            UpdateMaxBatchSize(_batch.Count);
            try { _onBatch(_batch); }
            finally { _batch.Clear(); }
        }
    }

    private void UpdateMaxBatchSize(int candidate)
    {
        var current = Volatile.Read(ref _maxBatchSize);
        while (candidate > current)
        {
            var previous = Interlocked.CompareExchange(ref _maxBatchSize, candidate, current);
            if (previous == current)
            {
                break;
            }

            current = previous;
        }
    }
}

using System.Diagnostics;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal enum BridgeQueueEnqueueResult
{
    BridgeStopped,
    Enqueued,
    Overflow
}

public sealed class SerialBridgeService : ISerialBridgeService
{
    private const string DeviceToVirtualOverflowMessage =
        "Bridge stopped: virtual COM consumer too slow";

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _arbiterSignal = new(0, 1);
    private readonly object _stateGate = new();
    private readonly IBridgeClock _clock;
    private readonly TimeSpan _manualQueueLimit;
    private readonly Func<string, SerialSettings, IBridgePort> _createPort;
    private readonly TimeSpan _portTimeout;
    internal TimeSpan PortTimeout => _portTimeout;
    private readonly TrafficNotifications _traffic = new();
    private BoundedByteQueue<BridgeRxChunk> _deviceToVirtualQueue;
    private BoundedByteQueue<byte[]> _virtualToDeviceQueue;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenRegistration _lifetimeRegistration;
    private CancellationToken _lifetimeToken;
    private IBridgePort? _virtualPort;
    private Task? _readerTask;
    private Task? _writerTask;
    private Task? _deviceWriterTask;
    private Task? _shutdownTask;
    private long _stopVersion;
    private string _virtualPortName = string.Empty;
    private string? _lastError;
    private string? _lastFaultReason;
    private long _deviceToVirtualByteCount;
    private long _deviceToVirtualChunkCount;
    private long _virtualToDeviceByteCount;
    private long _virtualToDeviceChunkCount;
    private long _droppedDeviceToVirtualByteCount;
    private long _droppedDeviceToVirtualChunkCount;
    private long _droppedVirtualToDeviceByteCount;
    private long _droppedVirtualToDeviceChunkCount;
    private long _errorCount;
    private long _queueOverflowCount;
    private long _replayLateCount;
    private double _lastDeviceToVirtualDelayMs;
    private double _maxDeviceToVirtualDelayMs;
    private double _maxReplayLatenessMs;
    private long _lastBridgeActivityTimestamp;
    private DateTimeOffset? _lastBridgeActivityAt;
    private int _manualTxIdleGuardMs = BridgeSettings.DefaultManualTxIdleGuardMs;
    private int _deviceToVirtualGroupTimeoutMs;
    private bool _deviceToVirtualWriteActive;
    private bool _virtualToDeviceWriteActive;
    private ManualTxState _manualTxState;
    private ManualRequest? _pendingManual;
    private bool _isRunning;
    private long _startedAt;
    private TimeSpan _lastDuration;
    private volatile bool _disposed;

    public SerialBridgeService()
        : this(new SystemBridgeClock())
    {
    }

    internal SerialBridgeService(IBridgeClock clock, TimeSpan? manualQueueLimit = null,
        Func<string, SerialSettings, IBridgePort>? createPort = null, TimeSpan? portTimeout = null)
    {
        _clock = clock;
        _manualQueueLimit = manualQueueLimit ?? SerialQueueWait.DefaultLimit;
        _createPort = createPort ?? CreateVirtualPort;
        _portTimeout = portTimeout ?? TimeSpan.FromSeconds(10);
        _deviceToVirtualQueue = CreateDeviceQueue(
            BridgeSettings.DefaultMaxQueuedChunks,
            BridgeSettings.DefaultMaxQueuedBytes);
        _virtualToDeviceQueue = CreateByteQueue(
            BridgeSettings.DefaultMaxQueuedChunks,
            BridgeSettings.DefaultMaxQueuedBytes);
    }

    // Non-blocking admission only. Publish the virtual read before the
    // scheduler can send it and cause an immediate device reply.
    internal Action<byte[], DateTimeOffset>? ObserveExternalInput { get; set; }
    internal Action? PrepareDeviceReception { get; set; }
    // Opt in only for a non-blocking native FIFO submission. Arbitrary
    // transport callbacks and manual operations stay on the scheduler.
    internal Func<byte[], CancellationToken, Task>? SubmitDeviceWrite { get; set; }

    public event EventHandler<string>? Error;

    public event EventHandler? StatusChanged;

    public event EventHandler<ManualTxStateChangedEventArgs>? ManualTxStateChanged;

    public bool IsRunning { get { lock (_stateGate) return _isRunning; } }

    public TimeSpan ConnectionDuration
    {
        get
        {
            lock (_stateGate)
                return _isRunning ? ElapsedSinceStart() : _lastDuration;
        }
    }

    private TimeSpan ElapsedSinceStart() =>
        TimeSpan.FromMilliseconds(TicksToMilliseconds(Math.Max(0, _clock.GetTimestamp() - _startedAt)));

    public (BridgeQueueSnapshot ToVirtual, BridgeQueueSnapshot ToDevice) ReadQueues(bool resetPeaks = false) =>
        (_deviceToVirtualQueue.Snapshot(resetPeaks), _virtualToDeviceQueue.Snapshot(resetPeaks));

    public string VirtualPortName { get { lock (_stateGate) return _virtualPortName; } }

    public string? LastError { get { lock (_stateGate) return _lastError; } }

    public string? LastFaultReason { get { lock (_stateGate) return _lastFaultReason; } }

    public DateTimeOffset? LastBridgeActivityAt { get { lock (_stateGate) return _lastBridgeActivityAt; } }

    public ManualTxState ManualTxState { get { lock (_stateGate) return _manualTxState; } }

    public long DeviceToVirtualByteCount => Interlocked.Read(ref _deviceToVirtualByteCount);
    public long DeviceToVirtualChunkCount => Interlocked.Read(ref _deviceToVirtualChunkCount);
    public long VirtualToDeviceByteCount => Interlocked.Read(ref _virtualToDeviceByteCount);
    public long VirtualToDeviceChunkCount => Interlocked.Read(ref _virtualToDeviceChunkCount);
    public long DroppedDeviceToVirtualByteCount => Interlocked.Read(ref _droppedDeviceToVirtualByteCount);
    public long DroppedDeviceToVirtualChunkCount => Interlocked.Read(ref _droppedDeviceToVirtualChunkCount);
    public long DroppedVirtualToDeviceByteCount => Interlocked.Read(ref _droppedVirtualToDeviceByteCount);
    public long DroppedVirtualToDeviceChunkCount => Interlocked.Read(ref _droppedVirtualToDeviceChunkCount);
    public long ErrorCount => Interlocked.Read(ref _errorCount);
    public long QueueOverflowCount => Interlocked.Read(ref _queueOverflowCount);
    public long ReplayLateCount => Interlocked.Read(ref _replayLateCount);

    public int PendingDeviceToVirtualChunkCount => _deviceToVirtualQueue.Count;
    public int PendingVirtualToDeviceChunkCount => _virtualToDeviceQueue.Count;
    public int PendingDeviceToVirtualByteCount => _deviceToVirtualQueue.ByteCount;
    public int PendingVirtualToDeviceByteCount => _virtualToDeviceQueue.ByteCount;
    public double OldestPendingChunkAgeMs => Math.Max(
        _deviceToVirtualQueue.OldestAgeMilliseconds,
        _virtualToDeviceQueue.OldestAgeMilliseconds);
    public double LastDeviceToVirtualDelayMs { get { lock (_stateGate) return _lastDeviceToVirtualDelayMs; } }
    public double MaxDeviceToVirtualDelayMs { get { lock (_stateGate) return _maxDeviceToVirtualDelayMs; } }
    public double MaxReplayLatenessMs { get { lock (_stateGate) return _maxReplayLatenessMs; } }

    public double ManualTxWaitMs
    {
        get
        {
            lock (_stateGate)
            {
                return _pendingManual is null
                    ? 0
                    : TicksToMilliseconds(Math.Max(0, _clock.GetTimestamp() - _pendingManual.QueuedTimestamp));
            }
        }
    }

    public double ManualTxIdleGuardRemainingMs
    {
        get
        {
            lock (_stateGate)
            {
                return GetIdleGuardRemainingMsLocked(_clock.GetTimestamp());
            }
        }
    }

    public int DeviceToVirtualGroupTimeoutMs
    {
        get { lock (_stateGate) return _deviceToVirtualGroupTimeoutMs; }
    }

    public async Task StartAsync(
        BridgeSettings settings,
        SerialSettings deviceSettings,
        Func<byte[], CancellationToken, Task> writeToDeviceAsync,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(deviceSettings);
        ArgumentNullException.ThrowIfNull(writeToDeviceAsync);

        var virtualPortName = settings.VirtualPortName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(virtualPortName))
        {
            throw new InvalidOperationException("Select a virtual COM port for the bridge.");
        }

        var maxChunks = Math.Clamp(settings.MaxQueuedChunks, 1, 65_536);
        var maxBytes = Math.Clamp(settings.MaxQueuedBytes, 64 * 1024, 256 * 1024 * 1024);
        var idleGuardMs = Math.Clamp(settings.ManualTxIdleGuardMs, 0, 10_000);

        var version = Volatile.Read(ref _stopVersion);
        void CheckStart()
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            if (version != Volatile.Read(ref _stopVersion))
                throw new OperationCanceledException("Bridge startup was stopped.");
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckStart();
            await StopCurrentAsync(cancellationToken).ConfigureAwait(false);
            CheckStart();
            // StopCurrent publishes stopped status, which disarms device
            // forwarding. Re-arm after that cleanup and before the first
            // virtual read can provoke a synchronous device reply.
            PrepareDeviceReception?.Invoke();
            var virtualPort = _createPort(virtualPortName, deviceSettings);
            lock (_stateGate) _virtualPort = virtualPort;
            var opening = Task.Run(() =>
            {
                BridgeCodePreparation.Prepare(SubmitDeviceWrite, ObserveExternalInput,
                    SubmitExternal, WriteExternalAsync, FinishExternalAsync);
                CheckStart();
                virtualPort.Open();
                if (virtualPort is Win32SerialTransport native) native.PrepareWriter();
            }, cancellationToken);
            try
            {
                await opening.WaitAsync(_portTimeout, cancellationToken).ConfigureAwait(false);
                CheckStart();
            }
            catch (Exception ex)
            {
                // A synchronous driver Open can outlive both the deadline and
                // the caller. Only its retirement may touch this port now.
                lock (_stateGate) _ = BeginShutdownLocked(out _, opening);
                if (ex is TimeoutException)
                    throw new TimeoutException("Bridge port open timed out. Waiting for driver cleanup.", ex);
                throw;
            }

            while (_arbiterSignal.Wait(0)) { }
            _deviceToVirtualQueue = CreateDeviceQueue(maxChunks, maxBytes);
            _virtualToDeviceQueue = CreateByteQueue(maxChunks, maxBytes);
            var bridgeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var lifetime = cancellationToken.Register(() => OnLifetimeEnded(bridgeCancellation));
            lock (_stateGate)
            {
                _cancellation = bridgeCancellation;
                _lifetimeRegistration = lifetime;
                _lifetimeToken = cancellationToken;
                _virtualPort = virtualPort;
                // Stop can race the gap between Open and publication. At this
                // point cleanup owns both the open port and its registrations.
                if (version != _stopVersion || _disposed || cancellationToken.IsCancellationRequested)
                {
                    _ = BeginShutdownLocked(out _);
                    throw new OperationCanceledException("Bridge startup was stopped.", cancellationToken);
                }
                _virtualPortName = virtualPortName;
                _lastError = null;
                _lastFaultReason = null;
                _manualTxIdleGuardMs = idleGuardMs;
                _manualTxState = ManualTxState.Idle;
                _pendingManual = null;
                _deviceToVirtualWriteActive = false;
                _virtualToDeviceWriteActive = false;
                _lastBridgeActivityTimestamp = _clock.GetTimestamp() - MillisecondsToTicks(idleGuardMs);
                _lastBridgeActivityAt = null;
                _startedAt = _clock.GetTimestamp();
                _isRunning = true;
                // Publish every worker before any worker can fault and begin shutdown.
                // Win32 waits on an overlapped event on its own reader thread.
                _readerTask = Task.Factory.StartNew(() => RunVirtualReaderAsync(virtualPort, bridgeCancellation.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                _writerTask = RunVirtualWriterAsync(virtualPort, bridgeCancellation.Token);
                var writer = SubmitDeviceWrite ?? writeToDeviceAsync;
                _deviceWriterTask = Task.Run(() => RunDeviceSchedulerAsync(writer, bridgeCancellation.Token));
            }

            // Cancellation can race the registration before we publish the run.
            if (cancellationToken.IsCancellationRequested)
            {
                OnLifetimeEnded(bridgeCancellation);
                cancellationToken.ThrowIfCancellationRequested();
            }
            RaiseStatusChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReportError($"Bridge start failed for {virtualPortName}: {ex.Message}");
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void OnLifetimeEnded(CancellationTokenSource run)
    {
        ManualTxStateChangedEventArgs? change;
        lock (_stateGate)
        {
            if (!_isRunning || !ReferenceEquals(run, _cancellation)) return;
            BeginShutdownLocked(out change);
        }
        RaiseManualTxStateChanged(change);
        RaiseStatusChanged();
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        StopWithinAsync(Stopwatch.GetTimestamp(), cancellationToken);

    private TimeSpan Remaining(long requestedAt)
    {
        var remaining = _portTimeout - Stopwatch.GetElapsedTime(requestedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    // Even a caller with no wait budget left must prevent an earlier Open
    // from publishing workers. Never close the handle concurrently with Open.
    internal void RequestStop()
    {
        ManualTxStateChangedEventArgs? change = null;
        lock (_stateGate)
        {
            _stopVersion++;
            if (_isRunning) _ = BeginShutdownLocked(out change);
        }
        RaiseManualTxStateChanged(change);
    }

    internal async Task StopWithinAsync(long requestedAt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequestStop();
        try
        {
            if (!await _lifecycleGate.WaitAsync(Remaining(requestedAt), cancellationToken).ConfigureAwait(false))
                throw new TimeoutException("Bridge shutdown timed out waiting for startup.");
            Task stopping;
            try
            {
                // Publish the shared shutdown before releasing admission.
                // StartAsync joins it before opening another port.
                stopping = StopCurrentAsync(cancellationToken, requestedAt);
            }
            finally { _lifecycleGate.Release(); }
            await stopping.ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            ReportError(ex.Message);
            throw;
        }
    }

    public void ConfigureDeviceToVirtualGrouping(int idleTimeoutMs)
    {
        var changed = false;
        lock (_stateGate)
        {
            var normalized = Math.Clamp(idleTimeoutMs, 0, 5_000);
            if (_deviceToVirtualGroupTimeoutMs != normalized)
            {
                _deviceToVirtualGroupTimeoutMs = normalized;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStatusChanged();
        }
    }

    public bool TryEnqueueDeviceChunk(BridgeRxChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (chunk.Bytes.Length == 0)
        {
            return true;
        }

        lock (_stateGate)
        {
            if (!_isRunning)
            {
                return false;
            }

            var queuedChunk = chunk with
            {
                DeviceToVirtualGroupTimeoutMs = _deviceToVirtualGroupTimeoutMs
            };
            if (_deviceToVirtualQueue.TryEnqueue(queuedChunk, queuedChunk.Bytes.Length))
            {
                Monitor.Pulse(_stateGate);
                MarkBridgeActivityLocked();
                return true;
            }
        }

        Interlocked.Increment(ref _droppedDeviceToVirtualChunkCount);
        Interlocked.Add(ref _droppedDeviceToVirtualByteCount, chunk.Bytes.Length);
        Interlocked.Increment(ref _queueOverflowCount);
        FaultBridge(DeviceToVirtualOverflowMessage);
        return false;
    }

    public async Task<ManualTransmitResult> QueueManualTransmitAsync(
        Func<CancellationToken, Task> transmitAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transmitAsync);
        var wait = SerialQueueWait.Begin(_manualQueueLimit);
        ManualRequest request;
        ManualTxStateChangedEventArgs? stateChange;
        lock (_stateGate)
        {
            if (!_isRunning)
            {
                return ManualTransmitResult.BridgeNotRunning;
            }

            if (_manualTxState != ManualTxState.Idle || _pendingManual is not null)
            {
                return ManualTransmitResult.Busy;
            }

            if (cancellationToken.IsCancellationRequested) return ManualTransmitResult.Canceled;
            request = new ManualRequest(transmitAsync, _clock.GetTimestamp(), wait, cancellationToken, _lifetimeToken);
            _pendingManual = request;
            stateChange = SetManualTxStateLocked(ManualTxState.WaitingForBridgeIdle);
        }

        RaiseManualTxStateChanged(stateChange);
        RaiseStatusChanged();
        // No scheduler wake-up, including an older signal, may dispatch a
        // request until waiting observers have run and cancellation is armed.
        using var registration = cancellationToken.Register(() => CancelWaitingManual(request));
        lock (_stateGate) request.Ready = true;
        SignalArbiter();
        var completion = request.Completion.Task;
        try
        {
            var remaining = wait.Remaining;
            if (remaining > TimeSpan.Zero)
                return await completion.WaitAsync(remaining).ConfigureAwait(false);
        }
        catch (TimeoutException) { } // Recheck the actual result if the timer and completion raced.
        // The physical queue checks the same deadline once dispatched.
        // Do not cancel a write that has already reached the driver.
        CancelWaitingManual(request, expired: true);
        return await completion.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { await StopAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException) { /* Already reported. The shutdown task still owns the port. */ }
        // A queued Stop and late worker can still use these managed semaphores.
        // Disposing one with outstanding waits can strand them forever.
    }

    private async Task RunVirtualReaderAsync(IBridgePort virtualPort, CancellationToken cancellationToken)
    {
        using var binding = SerialQueueWait.BindBridge(cancellationToken, _lifetimeToken);
        var buffer = new byte[8192];
        var submit = SubmitDeviceWrite;
        Task inFlight = Task.CompletedTask;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var bytesRead = await virtualPort.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (bytesRead <= 0)
                {
                    continue;
                }

                var receivedAt = DateTimeOffset.Now;
                if (cancellationToken.IsCancellationRequested || _lifetimeToken.IsCancellationRequested || !IsRunning)
                {
                    RecordStoppedRead(bytesRead);
                    return;
                }
                var chunk = buffer.AsSpan(0, bytesRead).ToArray();
                ObserveExternalInput?.Invoke(chunk, receivedAt);
                bool direct;
                BridgeQueueEnqueueResult enqueueResult;
                lock (_stateGate)
                {
                    // Reserve the same slot used by manual TX and the backlog
                    // reader. Never pass a queued byte or an in-flight write.
                    direct = submit is not null && _isRunning &&
                        !_virtualToDeviceWriteActive && _virtualToDeviceQueue.Count == 0;
                    if (direct)
                    {
                        _virtualToDeviceWriteActive = true;
                        enqueueResult = BridgeQueueEnqueueResult.Enqueued;
                    }
                    else
                    {
                        enqueueResult = TryEnqueueVirtualToDevice(_isRunning, _virtualToDeviceQueue, chunk);
                        // An active writer drains or signals the backlog on
                        // completion. Only wake a parked scheduler once.
                        if (enqueueResult == BridgeQueueEnqueueResult.Enqueued &&
                            !_virtualToDeviceWriteActive && _virtualToDeviceQueue.Count == 1)
                            SignalArbiter();
                    }
                    if (enqueueResult == BridgeQueueEnqueueResult.Enqueued) MarkBridgeActivityLocked();
                }

                if (direct)
                {
                    // Only admission runs on this thread. The physical worker
                    // owns the write; continue reading while it is in progress.
                    inFlight = WriteExternalAsync(chunk, submit!, drainBacklog: true, cancellationToken);
                    continue;
                }

                if (enqueueResult == BridgeQueueEnqueueResult.BridgeStopped)
                {
                    // Read completed while Stop was closing the port. These
                    // bytes never entered a queue, so shutdown cannot drain them.
                    RecordStoppedRead(bytesRead);
                    return;
                }

                if (enqueueResult == BridgeQueueEnqueueResult.Overflow)
                {
                    Interlocked.Increment(ref _droppedVirtualToDeviceChunkCount);
                    Interlocked.Add(ref _droppedVirtualToDeviceByteCount, chunk.Length);
                    Interlocked.Increment(ref _queueOverflowCount);
                    FaultBridge("Bridge stopped: physical COM consumer too slow");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            FaultBridge($"Bridge virtual-to-device failed: {ex.Message}");
        }
        finally
        {
            // Stop joins the reader before counting untouched queue entries.
            await inFlight.ConfigureAwait(false);
        }
    }

    private void RecordStoppedRead(int bytesRead)
    {
        Interlocked.Increment(ref _droppedVirtualToDeviceChunkCount);
        Interlocked.Add(ref _droppedVirtualToDeviceByteCount, bytesRead);
    }

    private Task RunVirtualWriterAsync(IBridgePort port, CancellationToken token) =>
        Task.Factory.StartNew(() => ForwardDeviceInputAsync(port, token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    // A live writer can park for the lifetime of the bridge. Finish the
    // entire dispatch frame, including the write's ReadOnlyMemory, first.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool ForwardLiveFrame(IBridgePort port, CancellationToken token, out BridgeRxChunk? timed)
    {
        timed = null;
        BridgeRxChunk? chunk;
        lock (_stateGate)
        {
            while (_isRunning && !token.IsCancellationRequested && _deviceToVirtualQueue.Count == 0)
                Monitor.Wait(_stateGate);
            if (!_isRunning || token.IsCancellationRequested) return false;
            if (!_deviceToVirtualQueue.TryDequeue(out chunk) || chunk is null) return true;
            _deviceToVirtualWriteActive = true;
        }
        if (chunk.DeviceToVirtualGroupTimeoutMs > 0)
        {
            // Pass the occupied slot to the asynchronous grouping path.
            timed = chunk;
            return true;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            _lifetimeToken.ThrowIfCancellationRequested();
            port.WriteAsync(chunk.Bytes, token).AsTask().GetAwaiter().GetResult();
            RecordVirtualWrite(chunk, _clock.GetTimestamp());
            return true;
        }
        catch (Exception ex)
        {
            RecordVirtualFailure(chunk.Bytes.Length, 1, ex);
            throw;
        }
        finally { ReleaseVirtualWrite(); }
    }

    private void RecordVirtualFailure(int bytes, int chunks, Exception error)
    {
        int confirmed = new SerialWriteResult(bytes, error).Confirmed;
        Interlocked.Add(ref _deviceToVirtualByteCount, confirmed);
        Interlocked.Add(ref _droppedDeviceToVirtualChunkCount, chunks);
        Interlocked.Add(ref _droppedDeviceToVirtualByteCount, bytes - confirmed);
    }

    private void ReleaseVirtualWrite()
    {
        lock (_stateGate)
        {
            _deviceToVirtualWriteActive = false;
            if (_manualTxState == ManualTxState.WaitingForBridgeIdle &&
                _pendingManual is { Ready: true } && _deviceToVirtualQueue.Count == 0)
                SignalArbiter();
        }
    }

    private async Task ForwardDeviceInputAsync(IBridgePort virtualPort, CancellationToken cancellationToken)
    {
        using var binding = SerialQueueWait.BindBridge(cancellationToken, _lifetimeToken);
        // In live mode, both queue wake-up and write completion stay on
        // this dedicated worker. A stalled pool otherwise releases many
        // frames together, causing the decoder to send a burst of commands.
        using var wake = cancellationToken.UnsafeRegister(static gate =>
        {
            lock (gate!) Monitor.PulseAll(gate);
        }, _stateGate);
        BridgeRxChunk? deferredChunk;
        try
        {
            do
            {
                if (!ForwardLiveFrame(virtualPort, cancellationToken, out deferredChunk)) return;
            }
            while (deferredChunk is null);
            await ForwardTimedInputAsync(virtualPort, deferredChunk, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            OnLifetimeEnded(_cancellation!);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            FaultBridge($"Bridge device-to-virtual write failed: {ex.Message}");
        }
    }

    // Once timed replay yields, the continuation can run on a pool thread.
    // Keep subsequent waits asynchronous even if grouping changes back.
    private async Task ForwardTimedInputAsync(IBridgePort virtualPort, BridgeRxChunk? deferredChunk,
        CancellationToken cancellationToken)
    {
        var replayer = new BridgeGapReplayer(_clock);
        var grouper = new BridgeDeviceChunkGrouper();
        int? replayGroupTimeoutMs = null;
        try
        {
            while (deferredChunk is not null || await _deviceToVirtualQueue.WaitToReadAsync(cancellationToken))
            {
                BridgeRxChunk? chunk;
                lock (_stateGate)
                {
                    if (deferredChunk is null && (!_isRunning || cancellationToken.IsCancellationRequested)) return;
                    chunk = deferredChunk;
                    deferredChunk = null;
                    if (chunk is null &&
                        (!_deviceToVirtualQueue.TryDequeue(out chunk) || chunk is null))
                    {
                        continue;
                    }

                    _deviceToVirtualWriteActive = true;
                }

                int acceptedBytes = chunk.Bytes.Length;
                int acceptedChunks = 1;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _lifetimeToken.ThrowIfCancellationRequested();
                    if (chunk.DeviceToVirtualGroupTimeoutMs > 0)
                    {
                        grouper.Append(chunk);
                        BridgeGroupFlushReason? flushReason = null;
                        while (!flushReason.HasValue)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var immediateReason = grouper.GetImmediateFlushReason(_clock.GetTimestamp());
                            if (immediateReason is BridgeGroupFlushReason.NativeIdleBoundary or
                                BridgeGroupFlushReason.MaximumSize)
                            {
                                flushReason = immediateReason;
                                break;
                            }

                            // An overdue writer is not evidence of a receive-side gap.
                            // Compare queued RX timestamps before flushing on elapsed time.
                            BridgeRxChunk? nextChunk;
                            lock (_stateGate)
                            {
                                _deviceToVirtualQueue.TryDequeue(out nextChunk);
                            }

                            if (nextChunk is not null)
                            {
                                flushReason = grouper.GetFlushReasonBeforeAppend(nextChunk);
                                if (!flushReason.HasValue)
                                {
                                    acceptedBytes += nextChunk.Bytes.Length;
                                    acceptedChunks++;
                                    grouper.Append(nextChunk);
                                    continue;
                                }

                                deferredChunk = nextChunk;
                                break;
                            }

                            var wait = grouper.GetNextWait(_clock.GetTimestamp());
                            if (wait.Delay <= TimeSpan.Zero)
                            {
                                flushReason = wait.TimeoutReason;
                                break;
                            }

                            // A wait timeout is a wake-up signal; recheck the queue and
                            // monotonic deadline before deciding that the group is complete.
                            await WaitForDeviceChunkAsync(wait.Delay, cancellationToken);
                        }

                        chunk = grouper.BuildAndReset(flushReason!.Value);
                    }

                    if (replayGroupTimeoutMs.HasValue &&
                        replayGroupTimeoutMs.Value != chunk.DeviceToVirtualGroupTimeoutMs)
                    {
                        replayer.Reset();
                    }

                    replayGroupTimeoutMs = chunk.DeviceToVirtualGroupTimeoutMs;

                    await WriteDeviceChunkToVirtualAsync(
                        virtualPort,
                        replayer,
                        chunk,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    RecordVirtualFailure(acceptedBytes, acceptedChunks, ex);
                    throw;
                }
                finally { ReleaseVirtualWrite(); }
            }
        }
        finally
        {
            if (deferredChunk is not null)
            {
                Interlocked.Increment(ref _droppedDeviceToVirtualChunkCount);
                Interlocked.Add(ref _droppedDeviceToVirtualByteCount, deferredChunk.Bytes.Length);
            }
        }
    }

    private async Task<bool> WaitForDeviceChunkAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(timeout);
        try
        {
            return await _deviceToVirtualQueue.WaitToReadAsync(timeoutCancellation.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task WriteDeviceChunkToVirtualAsync(
        IBridgePort virtualPort,
        BridgeGapReplayer replayer,
        BridgeRxChunk chunk,
        CancellationToken cancellationToken)
    {
        // Live input already carries the device's timing. Replaying small
        // intervals with a second OS timer adds a full tick to many writes.
        var replay = chunk.DeviceToVirtualGroupTimeoutMs > 0
            ? await replayer.WaitUntilDueAsync(chunk, cancellationToken)
            : default;
        if (replay.LatenessMilliseconds > 0)
        {
            Interlocked.Increment(ref _replayLateCount);
            lock (_stateGate)
            {
                _maxReplayLatenessMs = Math.Max(_maxReplayLatenessMs, replay.LatenessMilliseconds);
            }
        }

        _lifetimeToken.ThrowIfCancellationRequested();
        await virtualPort.WriteAsync(chunk.Bytes, cancellationToken);
        var completedAt = _clock.GetTimestamp();
        if (chunk.DeviceToVirtualGroupTimeoutMs > 0) replayer.RecordWriteCompleted(chunk, completedAt);
        RecordVirtualWrite(chunk, completedAt);
    }

    private void RecordVirtualWrite(BridgeRxChunk chunk, long completedAt)
    {
        var delayMs = TicksToMilliseconds(Math.Max(0, completedAt - chunk.ReceivedTimestamp));
        lock (_stateGate)
        {
            _lastDeviceToVirtualDelayMs = delayMs;
            _maxDeviceToVirtualDelayMs = Math.Max(_maxDeviceToVirtualDelayMs, delayMs);
            MarkBridgeActivityLocked();
        }

        Interlocked.Add(ref _deviceToVirtualByteCount, chunk.Bytes.Length);
        var count = Interlocked.Increment(ref _deviceToVirtualChunkCount);
        RaiseStatusChangedPeriodically(count);
    }

    private Task SubmitExternal(byte[] bytes, Func<byte[], CancellationToken, Task> writer, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            _lifetimeToken.ThrowIfCancellationRequested();
            return writer(bytes, token);
        }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    private Task WriteExternalAsync(byte[] bytes, Func<byte[], CancellationToken, Task> writer,
        bool drainBacklog, CancellationToken cancellationToken)
    {
        // Start the physical FIFO admission before initializing the async
        // completion path. Even a synchronous rejection is accounted for there.
        var pending = SubmitExternal(bytes, writer, cancellationToken);
        return FinishExternalAsync(pending, bytes, writer, drainBacklog, cancellationToken);
    }

    private async Task FinishExternalAsync(Task pending, byte[] bytes, Func<byte[], CancellationToken, Task> writer,
        bool drainBacklog, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await pending.ConfigureAwait(false);
                Interlocked.Add(ref _virtualToDeviceByteCount, bytes.Length);
                var count = Interlocked.Increment(ref _virtualToDeviceChunkCount);
                lock (_stateGate) MarkBridgeActivityLocked();
                RaiseStatusChangedPeriodically(count);
            }
            catch (Exception ex)
            {
                int confirmed = new SerialWriteResult(bytes.Length, ex).Confirmed;
                Interlocked.Add(ref _virtualToDeviceByteCount, confirmed);
                Interlocked.Increment(ref _droppedVirtualToDeviceChunkCount);
                Interlocked.Add(ref _droppedVirtualToDeviceByteCount, bytes.Length - confirmed);
                if (ex is OperationCanceledException && _lifetimeToken.IsCancellationRequested)
                    OnLifetimeEnded(_cancellation!);
                else if (!cancellationToken.IsCancellationRequested)
                    FaultBridge($"Bridge physical write scheduler failed: {ex.Message}");
            }

            lock (_stateGate)
            {
                // Keep the slot while handing an already queued command to
                // the same native writer. Check for work and release atomically
                // so a concurrent reader cannot strand a newly queued chunk.
                if (!drainBacklog || !_isRunning || cancellationToken.IsCancellationRequested ||
                    !_virtualToDeviceQueue.TryDequeue(out var next) || next is null)
                {
                    _virtualToDeviceWriteActive = false;
                    if (drainBacklog && _pendingManual is { Ready: true }) SignalArbiter();
                    return;
                }
                bytes = next;
            }
            pending = SubmitExternal(bytes, writer, cancellationToken);
        }
    }

    private async Task RunDeviceSchedulerAsync(
        Func<byte[], CancellationToken, Task> writeToDeviceAsync,
        CancellationToken cancellationToken)
    {
        using var binding = SerialQueueWait.BindBridge(cancellationToken, _lifetimeToken);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[]? bridgeBytes = null;
                ManualRequest? manual = null;
                ManualTxStateChangedEventArgs? stateChange = null;
                double waitMs = Timeout.Infinite;
                lock (_stateGate)
                {
                    if (!_isRunning) return;
                    if (!_virtualToDeviceWriteActive && _virtualToDeviceQueue.TryDequeue(out bridgeBytes) && bridgeBytes is not null)
                    {
                        _virtualToDeviceWriteActive = true;
                    }
                    else if (_pendingManual is { Ready: true } && _manualTxState == ManualTxState.WaitingForBridgeIdle)
                    {
                        waitMs = GetIdleGuardRemainingMsLocked(_clock.GetTimestamp());
                        if (waitMs <= 0 &&
                            _deviceToVirtualQueue.Count == 0 &&
                            _virtualToDeviceQueue.Count == 0 &&
                            !_deviceToVirtualWriteActive &&
                            !_virtualToDeviceWriteActive)
                        {
                            manual = _pendingManual;
                            stateChange = SetManualTxStateLocked(ManualTxState.Sending);
                            _virtualToDeviceWriteActive = true;
                        }
                        else if (waitMs <= 0)
                        {
                            waitMs = Timeout.Infinite;
                        }
                    }
                }

                RaiseManualTxStateChanged(stateChange);

                if (bridgeBytes is not null)
                {
                    await WriteExternalAsync(bridgeBytes, writeToDeviceAsync, drainBacklog: false, cancellationToken);
                    continue;
                }

                if (manual is not null)
                {
                    var result = ManualTransmitResult.Canceled;
                    Exception? manualError = null;
                    CancellationTokenSource? sending = null;
                    try
                    {
                        lock (_stateGate)
                        {
                            if (!_isRunning || !ReferenceEquals(_pendingManual, manual)) continue;
                            sending = manual.Sending = CancellationTokenSource.CreateLinkedTokenSource(
                                cancellationToken, manual.Caller);
                        }
                        await manual.Wait.DispatchAsync(manual.TransmitAsync, sending.Token, manual.Caller, manual.Lifetime);
                        result = ManualTransmitResult.Sent;
                    }
                    catch (OperationCanceledException ex) when (ex.InnerException is not SerialWriteInterruptedException &&
                        (cancellationToken.IsCancellationRequested || manual.Caller.IsCancellationRequested ||
                            manual.Lifetime.IsCancellationRequested || sending?.IsCancellationRequested == true))
                    {
                        result = ManualTransmitResult.Canceled;
                    }
                    catch (Exception ex)
                    {
                        result = ManualTransmitResult.Failed;
                        manualError = ex;
                    }
                    finally
                    {
                        ManualTxStateChangedEventArgs? completedStateChange = null;
                        CancellationTokenSource? finished;
                        lock (_stateGate)
                        {
                            finished = manual.Sending;
                            manual.Sending = null;
                            if (manualError is SerialQueueExpiredException)
                                manual.Completion.TrySetException(manualError);
                            else
                                manual.Completion.TrySetResult(result);
                            if (_cancellation?.Token == cancellationToken)
                            {
                                if (ReferenceEquals(_pendingManual, manual))
                                {
                                    _pendingManual = null;
                                    completedStateChange = SetManualTxStateLocked(ManualTxState.Idle);
                                }

                                _virtualToDeviceWriteActive = false;
                            }
                        }

                        finished?.Dispose();
                        RaiseManualTxStateChanged(completedStateChange);
                        RaiseStatusChanged();
                    }

                    if (manualError is not null and not SerialQueueExpiredException && !cancellationToken.IsCancellationRequested)
                    {
                        FaultBridge($"Bridge manual TX failed: {manualError.Message}");
                        return;
                    }

                    continue;
                }

                await WaitForArbiterSignalAsync(waitMs, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            FaultBridge($"Bridge physical write scheduler failed: {ex.Message}");
        }
    }

    private async Task WaitForArbiterSignalAsync(double waitMs, CancellationToken cancellationToken)
    {
        if (double.IsPositiveInfinity(waitMs) || waitMs == Timeout.Infinite)
        {
            await _arbiterSignal.WaitAsync(cancellationToken);
            return;
        }

        if (waitMs <= 0)
        {
            await Task.Yield();
            return;
        }

        await _arbiterSignal.WaitAsync(TimeSpan.FromMilliseconds(waitMs), cancellationToken);
    }

    private void CancelWaitingManual(ManualRequest request, bool expired = false)
    {
        var canceled = false;
        ManualTxStateChangedEventArgs? stateChange = null;
        lock (_stateGate)
        {
            if (ReferenceEquals(_pendingManual, request) &&
                _manualTxState == ManualTxState.WaitingForBridgeIdle)
            {
                _pendingManual = null;
                stateChange = SetManualTxStateLocked(ManualTxState.Idle);
                canceled = true;
            }
        }

        if (canceled)
        {
            RaiseManualTxStateChanged(stateChange);
            if (expired && !request.Caller.IsCancellationRequested)
                request.Completion.TrySetException(new SerialQueueExpiredException());
            else
                request.Completion.TrySetResult(ManualTransmitResult.Canceled);
            SignalArbiter();
            RaiseStatusChanged();
        }
    }

    private void FaultBridge(string message)
    {
        ManualTxStateChangedEventArgs? stateChange;
        lock (_stateGate)
        {
            if (!_isRunning)
            {
                return;
            }

            _lastError = message;
            _lastFaultReason = message;
            BeginShutdownLocked(out stateChange);
        }

        Interlocked.Increment(ref _errorCount);
        RaiseManualTxStateChanged(stateChange);
        SerialObservers.Raise(this, Error, message, nameof(Error));
        RaiseStatusChanged();
    }

    private async Task StopCurrentAsync(CancellationToken cancellationToken, long? requestedAt = null)
    {
        Task shutdown;
        ManualTxStateChangedEventArgs? stateChange;
        lock (_stateGate)
        {
            shutdown = BeginShutdownLocked(out stateChange);
        }

        RaiseManualTxStateChanged(stateChange);
        RaiseStatusChanged();
        // Cancel only this wait. The shutdown and its resources remain tracked
        // until Close/Dispose AND all workers have actually finished.
        var timeout = requestedAt is long start ? Remaining(start) : _portTimeout;
        try { await shutdown.WaitAsync(timeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("Bridge shutdown timed out. Previous port cleanup is still pending.", ex);
        }

        lock (_stateGate)
        {
            if (!ReferenceEquals(_shutdownTask, shutdown)) return;
            _cancellation = null;
            _virtualPort = null;
            _readerTask = null;
            _writerTask = null;
            _deviceWriterTask = null;
            _shutdownTask = null;
        }

        RaiseStatusChanged();
    }

    // Called under _stateGate. Faults and explicit stops share exactly one cleanup.
    private Task BeginShutdownLocked(out ManualTxStateChangedEventArgs? stateChange, Task? opening = null)
    {
        stateChange = null;
        if (_shutdownTask is not null) return _shutdownTask;

        if (_isRunning) _lastDuration = ElapsedSinceStart();
        _isRunning = false;
        Monitor.PulseAll(_stateGate);
        var manual = _pendingManual;
        // An in-flight callback may already have delivered bytes. Only the
        // scheduler can settle it and clear Sending. Stop owns its source.
        var sending = manual?.Sending;
        if (sending is null)
        {
            _pendingManual = null;
            stateChange = SetManualTxStateLocked(ManualTxState.Idle);
            manual?.Completion.TrySetResult(ManualTransmitResult.Canceled);
        }
        else
        {
            manual!.Sending = null;
        }

        var cancellation = _cancellation;
        var lifetime = _lifetimeRegistration;
        _lifetimeRegistration = default;
        var virtualPort = _virtualPort;
        var workers = new[] { _readerTask, _writerTask, _deviceWriterTask }
            .OfType<Task>().ToArray();
        var deviceQueue = _deviceToVirtualQueue;
        var virtualQueue = _virtualToDeviceQueue;
        if (cancellation is null && virtualPort is null && workers.Length == 0)
        {
            return Task.CompletedTask;
        }

        // Publish the stop before another scheduler turn can dispatch. Run
        // potentially blocking cancellation callbacks off the state lock.
        // Signal the active request directly. Cancellation callbacks on the
        // bridge lifetime token can run later or wait on unrelated work.
        var cancelManual = sending?.CancelAsync() ?? Task.CompletedTask;
        var cancel = cancellation?.CancelAsync() ?? Task.CompletedTask;
        return _shutdownTask = Task.Run(async () =>
        {
            try
            {
                if (opening is not null)
                {
                    try { await opening.ConfigureAwait(false); }
                    catch (Exception) { /* Start already failed or its caller stopped waiting. */ }
                }
                try { await Task.WhenAll(cancel, cancelManual).ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { ReportError($"Bridge cancellation failed: {ex.Message}"); }
                deviceQueue.TryComplete();
                virtualQueue.TryComplete();
                SignalArbiter();
                SafeCloseAndDispose(virtualPort);
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ReportError($"Bridge shutdown failed: {ex.Message}"); }
            finally
            {
                // The single readers and in-flight writes are finished. Count
                // untouched backlog exactly once, even if StopAsync's caller left.
                while (deviceQueue.TryDequeue(out var device) && device is not null)
                {
                    Interlocked.Increment(ref _droppedDeviceToVirtualChunkCount);
                    Interlocked.Add(ref _droppedDeviceToVirtualByteCount, device.Bytes.Length);
                }
                while (virtualQueue.TryDequeue(out var pending) && pending is not null)
                {
                    Interlocked.Increment(ref _droppedVirtualToDeviceChunkCount);
                    Interlocked.Add(ref _droppedVirtualToDeviceByteCount, pending.Length);
                }
                await lifetime.DisposeAsync().ConfigureAwait(false);
                // Keep the original token stable until all writers have
                // finished checking it, including delayed cancellation.
                lock (_stateGate) _lifetimeToken = default;
                sending?.Dispose();
                cancellation?.Dispose();
            }
        });
    }

    private void MarkBridgeActivityLocked()
    {
        _lastBridgeActivityTimestamp = _clock.GetTimestamp();
        _lastBridgeActivityAt = DateTimeOffset.Now;
    }

    private double GetIdleGuardRemainingMsLocked(long now)
    {
        if (_lastBridgeActivityTimestamp == 0) return 0;
        var elapsedMs = TicksToMilliseconds(Math.Max(0, now - _lastBridgeActivityTimestamp));
        return Math.Max(0, _manualTxIdleGuardMs - elapsedMs);
    }

    private long MillisecondsToTicks(double milliseconds) =>
        (long)Math.Ceiling(milliseconds * _clock.Frequency / 1000d);

    private double TicksToMilliseconds(long ticks) => ticks * 1000d / _clock.Frequency;

    private void SignalArbiter()
    {
        if (_arbiterSignal.CurrentCount != 0) return;
        try { _arbiterSignal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void ReportError(string message)
    {
        Interlocked.Increment(ref _errorCount);
        lock (_stateGate) _lastError = message;
        SerialObservers.Raise(this, Error, message, nameof(Error));
        RaiseStatusChanged();
    }

    private void RaiseStatusChangedPeriodically(long count)
    {
        if (count == 1 || _traffic.TryNotify(System.Diagnostics.Stopwatch.GetTimestamp())) RaiseStatusChanged();
    }

    private void RaiseStatusChanged() => SerialObservers.Status(this, StatusChanged);

    private ManualTxStateChangedEventArgs? SetManualTxStateLocked(ManualTxState state)
    {
        if (_manualTxState == state)
        {
            return null;
        }

        var previous = _manualTxState;
        _manualTxState = state;
        return new ManualTxStateChangedEventArgs(previous, state);
    }

    private void RaiseManualTxStateChanged(ManualTxStateChangedEventArgs? args)
    {
        if (args is null)
        {
            return;
        }

        SerialObservers.Raise(this, ManualTxStateChanged, args, nameof(ManualTxStateChanged));
    }

    internal static BridgeQueueEnqueueResult TryEnqueueVirtualToDevice(
        bool bridgeRunning,
        BoundedByteQueue<byte[]> queue,
        byte[] chunk)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(chunk);
        if (!bridgeRunning)
        {
            return BridgeQueueEnqueueResult.BridgeStopped;
        }

        return queue.TryEnqueue(chunk, chunk.Length)
            ? BridgeQueueEnqueueResult.Enqueued
            : BridgeQueueEnqueueResult.Overflow;
    }

    private static BoundedByteQueue<BridgeRxChunk> CreateDeviceQueue(int chunks, int bytes) => new(chunks, bytes);
    private static BoundedByteQueue<byte[]> CreateByteQueue(int chunks, int bytes) => new(chunks, bytes);

    internal static IBridgePort CreateVirtualPort(string portName, SerialSettings settings) =>
        new Win32SerialTransport(new SerialSettings { PortName = portName, BaudRate = settings.BaudRate }, new());

    private static void SafeCloseAndDispose(IBridgePort? serialPort)
    {
        if (serialPort is null) return;
        try { serialPort.Close(); } catch { }
        try { serialPort.Dispose(); } catch { }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record ManualRequest(
        Func<CancellationToken, Task> TransmitAsync,
        long QueuedTimestamp,
        SerialQueueWait Wait,
        CancellationToken Caller,
        CancellationToken Lifetime)
    {
        public bool Ready { get; set; }
        public CancellationTokenSource? Sending { get; set; }
        public TaskCompletionSource<ManualTransmitResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

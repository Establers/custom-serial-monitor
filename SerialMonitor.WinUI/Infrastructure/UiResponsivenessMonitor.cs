using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace SerialMonitor.WinUI.Infrastructure;

[Flags]
internal enum UiActivity
{
    None = 0,
    CreateTab = 1,
    LoadXaml = 2,
    LogBatch = 4,
    SearchPage = 8,
    SearchScroll = 16
}

internal readonly record struct UiDelay(bool Pending, long DispatchMs, long ProbeGapMs, long GcMs,
    int CpuPercent, long StallCount, long LongDelayCount, long MaximumMs, long Probe)
{
    internal UiActivity Sampled { get; init; }
    internal string? EarlierPeak { get; init; }
    private string State => Pending ? "pending" : DispatchMs >= 250 ? "recovered" : "late probe";
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"UI {State} dispatch={DispatchMs}ms probeGap={ProbeGapMs}ms gc={GcMs}ms systemCpu={CpuPercent}% delays={StallCount} over1s={LongDelayCount} max={MaximumMs}ms probe={Probe} sampled={Sampled}") +
        (EarlierPeak is null ? "" : Environment.NewLine + "Peak " + EarlierPeak);
}

// One monitor per window, independent of the number of visible and hidden tabs.
// No device data or controls are read by the worker. One outstanding probe,
// with a single independent window wake-up if dispatch stops.
internal sealed class UiResponsivenessMonitor(
    Func<Action, bool> post, TimeProvider clock, Func<int> sampleCpu,
    Func<TimeSpan> readPause, Action<UiDelay> report, Action<UiStackRequest>? trace = null,
    Action<long>? wake = null) : IDisposable
{
    private const int IntervalMs = 100;
    private const int RecoverySamples = 20;
    private readonly int[] _recoveryCpu = new int[RecoverySamples];
    private int _recoveryIndex;
    private readonly object _gate = new();
    private ITimer? _timer;
    private int _sampling;
    private bool _disposed, _waiting, _reported;
    private bool _wakeRequested, _windowResponded, _retryPosted;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private UiStackRequest? _traceRequest;
    private long _posted;
    private long _nextPendingMs;
    private long? _previousPulse;
    private long _probeGap;
    private TimeSpan _gc, _previousPause;
    private int _cpu = -1, _busySamples, _healthySamples;
    private volatile bool _underPressure;
    private long _stalls, _longDelays, _maximum;
    private string? _peak;
    private volatile UiActivity _active;
    private UiActivity _sampled;

    // Only the UI thread enters these synchronous scopes. Sampling reads a
    // small flag set without blocking dispatch or retaining any UI objects.
    internal readonly struct ActivityScope : IDisposable
    {
        private readonly UiResponsivenessMonitor _owner;
        private readonly UiActivity _prior;

        internal ActivityScope(UiResponsivenessMonitor owner, UiActivity activity)
        {
            _owner = owner;
            _prior = owner._active;
            owner._active = _prior | activity;
        }

        public void Dispose() => _owner._active = _prior;
    }

    internal ActivityScope Track(UiActivity activity) => new(this, activity);

    internal bool UnderPressure => _underPressure;
    internal long StallCount => Interlocked.Read(ref _stalls);
    internal long LongDelayCount => Interlocked.Read(ref _longDelays);
    internal string Summary => string.Create(CultureInfo.InvariantCulture,
        $"UI delays >=250ms: {StallCount}, >=1s: {LongDelayCount}, max: {Interlocked.Read(ref _maximum)}ms, reduced refresh: {UnderPressure}");

    internal static UiResponsivenessMonitor Start(DispatcherQueue dispatcher, Action<long> wake)
    {
        var cpu = new SystemCpuSampler();
        var monitor = new UiResponsivenessMonitor(new UiThreadDispatcher(dispatcher).TryEnqueue,
            TimeProvider.System, cpu.Sample, GC.GetTotalPauseDuration, RuntimeDiagnostics.RecordUiDelay,
            RuntimeDiagnostics.RecordStackRequest, wake);
        var interval = TimeSpan.FromMilliseconds(IntervalMs);
        monitor._timer = TimeProvider.System.CreateTimer(static state =>
            ((UiResponsivenessMonitor)state!).Pulse(), monitor, interval, interval);
        return monitor;
    }

    internal void Pulse()
    {
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            var cpu = sampleCpu();
            lock (_gate)
            {
                if (_disposed) return;
                _cpu = cpu;
                var now = clock.GetTimestamp();
                if (_waiting)
                {
                    _sampled |= _active;
                    var delay = (long)clock.GetElapsedTime(_posted, now).TotalMilliseconds;
                    if (delay >= 250 && trace is not null && !_traceRequest.HasValue)
                    {
                        var request = new UiStackRequest(_threadId, _posted, true);
                        _traceRequest = request;
                        NotifyObserver(request);
                    }
                    if (delay >= _nextPendingMs)
                    {
                        // Refresh the duration even if the app never recovers. Skip missed
                        // milestones after a late timer tick and keep one outstanding probe.
                        _nextPendingMs = delay switch
                        {
                            < 5000 => 5000,
                            < 30000 => 30000,
                            _ => (delay / 60000 + 1) * 60000
                        };
                        _underPressure = true;
                        _healthySamples = 0;
                        Record(delay, pending: true);
                    }
                    if (!_wakeRequested && delay >= 2000 && wake is not null)
                    {
                        _wakeRequested = true;
                        // Only post a message. Never synchronously call the UI under _gate.
                        wake(_posted);
                    }
                    return;
                }
                _probeGap = _previousPulse is long before
                    ? Math.Max(0, (long)clock.GetElapsedTime(before, now).TotalMilliseconds - IntervalMs) : 0;
                _previousPulse = _posted = now;
                // A GC or suspended process can delay the sampling thread
                // itself. Keep that interval separate from the UI queue wait.
                var pause = readPause();
                _gc = _probeGap >= 250 ? _previousPause : pause;
                _previousPause = pause;
                _reported = false;
                _nextPendingMs = 1000;
                _wakeRequested = _windowResponded = _retryPosted = false;
                _sampled = _active;
                _waiting = true;
            }
            var stamp = _posted;
            if (!post(() => Respond(stamp))) Dispose();
        }
        catch (Exception error)
        {
            Dispose();
            RuntimeDiagnostics.RecordError(nameof(UiResponsivenessMonitor), error);
        }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    internal bool WindowResponded(long stamp)
    {
        lock (_gate)
        {
            if (_disposed || !_waiting || !_wakeRequested || _windowResponded || stamp != _posted) return false;
            _windowResponded = true;
            return true;
        }
    }

    internal bool RetryDispatch(long stamp)
    {
        lock (_gate)
        {
            if (_disposed || !_waiting || !_windowResponded || _retryPosted || stamp != _posted) return false;
            _retryPosted = true;
        }
        // A high-priority callback alone cannot prove that normal work is running.
        return post(() => Respond(stamp));
    }

    internal bool DispatchStalled
    {
        get
        {
            lock (_gate)
                return !_disposed && _waiting && _wakeRequested && clock.GetElapsedTime(_posted).TotalSeconds >= 5;
        }
    }

    private void Respond(long stamp)
    {
        try { ObserveResponse(stamp); }
        catch (Exception error)
        {
            // A diagnostic failure cannot escape a WinRT dispatcher callback.
            Dispose();
            RuntimeDiagnostics.RecordError(nameof(UiResponsivenessMonitor), error);
        }
    }

    private void ObserveResponse(long stamp)
    {
        lock (_gate)
        {
            if (_disposed || !_waiting || stamp != _posted) return;
            _waiting = false;
            EndTrace();
            var now = clock.GetTimestamp();
            var delay = (long)clock.GetElapsedTime(_posted, now).TotalMilliseconds;
            // Do not count this outstanding probe again as a late timer tick.
            if (delay >= IntervalMs)
            {
                _previousPulse = now;
                _previousPause = readPause();
            }
            if (delay >= 250 || _probeGap >= 250) Record(delay, pending: false);
            if (_cpu >= 85 || delay >= 40)
            {
                _busySamples = Math.Min(3, _busySamples + 1);
                if (delay >= 100 || _busySamples == 3) _underPressure = true;
            }
            else _busySamples = 0;

            if (!_underPressure) return;
            // Require two seconds of responsive dispatch. A single unrelated CPU
            // spike counts toward the average, but does not restart the whole window.
            if (delay >= 20 || _busySamples == 3)
            {
                _healthySamples = 0;
                return;
            }
            _recoveryCpu[_recoveryIndex] = Math.Max(0, _cpu);
            _recoveryIndex = (_recoveryIndex + 1) % RecoverySamples;
            _healthySamples = Math.Min(RecoverySamples, _healthySamples + 1);
            if (_healthySamples == RecoverySamples && _cpu < 75 && _recoveryCpu.Sum() < 75 * RecoverySamples)
                _underPressure = false;
        }
    }

    private void Record(long delay, bool pending)
    {
        if (!_reported && delay >= 250)
        {
            _stalls++;
            if (delay >= 1000) _longDelays++;
            _reported = true;
        }
        _maximum = Math.Max(_maximum, delay);
        var gc = (long)(readPause() - _gc).TotalMilliseconds;
        var sample = new UiDelay(pending, delay, _probeGap, gc, _cpu, _stalls, _longDelays, _maximum, _posted)
        {
            Sampled = _sampled
        };
        // The background writer keeps only the latest report. Preserve the
        // worst dispatch alongside it, without recursively retaining history.
        if (delay == _maximum && delay >= 250)
            _peak = $"{clock.GetUtcNow():O} {sample}";
        else
            sample = sample with { EarlierPeak = _peak };
        report(sample);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            EndTrace();
            _underPressure = false;
        }
        _timer?.Dispose();
    }

    private void EndTrace()
    {
        if (_traceRequest is not { } request) return;
        _traceRequest = null;
        NotifyObserver(request with { Waiting = false });
    }

    private void NotifyObserver(UiStackRequest request)
    {
        try { trace?.Invoke(request); }
        catch (Exception) { /* A failed stack request cannot disable the heartbeat. */ }
    }

    private sealed class SystemCpuSampler
    {
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        private long _idle, _total;
        public int Sample()
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) return -1;
            // Windows includes idle time in kernel time.
            var total = kernel + user;
            var elapsed = total - _total;
            var busy = elapsed - (idle - _idle);
            var result = _total == 0 || elapsed <= 0 ? -1 : (int)Math.Clamp(100d * busy / elapsed, 0, 100);
            _total = total;
            _idle = idle;
            return result;
        }
    }
}

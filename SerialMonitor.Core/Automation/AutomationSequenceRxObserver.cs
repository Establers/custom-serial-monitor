using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.Core.Sequences;

namespace SerialMonitor.Core.Automation;

// A TX arms all its subsequent RX checks together. This includes replies
// received during send, capture, delay and earlier checks without buffering
// the whole reply or rereading an ever-growing capture for each check.
internal sealed class AutomationSequenceRxObserver : IAsyncDisposable
{
    private readonly record struct Work(byte[]? Bytes, long Offset, long Timestamp, Check[] Checks,
        TaskCompletionSource? Barrier, Check? Close = null);
    private readonly Channel<Work> _queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(1024)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly TextDecoderContext _decoder;
    private readonly Task _worker;
    private Check[] _checks = [];
    private long _pending, _accepted;
    public string SendStatus { get; set; }

    public AutomationSequenceRxObserver(Encoding encoding, bool hasTx)
    {
        SendStatus = hasTx ? "not_sent" : "not_requested";
        _decoder = new(encoding);
        _worker = Task.Run(ConsumeAsync);
    }

    // Called only for accepted capture chunks. Enqueue immutable references
    // under a short lock, never decode, match or wait for disk on serial RX.
    public bool TryOffer(byte[] bytes, long timestamp)
    {
        lock (_gate)
        {
            if (Interlocked.Add(ref _pending, bytes.Length) <= 8L * 1024 * 1024 &&
                _queue.Writer.TryWrite(new(bytes, _accepted, timestamp, _checks, null)))
            {
                _accepted += bytes.Length;
                return true;
            }
            Interlocked.Add(ref _pending, -bytes.Length);
            return false;
        }
    }

    public long Arm(Check[] checks)
    {
        lock (_gate)
        {
            if (_worker.IsFaulted) throw _worker.Exception!.GetBaseException();
            var timestamp = Stopwatch.GetTimestamp();
            foreach (var check in checks) check.Arm(_accepted, timestamp);
            _checks = checks;
            return _accepted;
        }
    }

    // A marker drains all accepted chunks through this boundary, including
    // the last byte of a match received just before the timer elapsed.
    public async Task DrainAsync(CancellationToken token, Check? close = null)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_queue.Writer.TryWrite(new(null, 0, 0, [], barrier, close)))
                throw new AutomationException("rx_gap", "RX Check queue exhausted. Evidence is incomplete.");
        }
        var completed = await Task.WhenAny(_worker, barrier.Task).WaitAsync(token).ConfigureAwait(false);
        await completed.ConfigureAwait(false);
    }

    private async Task ConsumeAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
        {
            if (work.Barrier is { } barrier)
            {
                work.Close?.Close();
                barrier.TrySetResult();
                continue;
            }
            var bytes = work.Bytes!;
            for (var i = 0; i < bytes.Length; i += 4096)
            {
                var count = Math.Min(4096, bytes.Length - i);
                _stop.Token.ThrowIfCancellationRequested();
                foreach (var check in work.Checks)
                    check.Observe(bytes.AsSpan(i, count), work.Offset + i, work.Timestamp, _decoder);
                _decoder.Observe(bytes.AsSpan(i, count));
            }
            Interlocked.Add(ref _pending, -bytes.Length);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _stop.Cancel();
        try { await _worker.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }

    internal sealed class Check(ResponsePattern pattern)
    {
        private readonly TaskCompletionSource _matched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _startTime, _deadline = long.MaxValue, _base = -1;
        public long Start { get; private set; }
        public long End { get; private set; }
        public Task Matched => _matched.Task;
        public long? MatchOffset => _base + pattern.MatchOffset;
        public int? MatchLength => pattern.MatchOffset is null ? null : pattern.Length;

        internal void Arm(long offset, long timestamp)
        {
            Start = End = offset;
            _startTime = timestamp;
        }

        public void StartWindow(int milliseconds) =>
            Volatile.Write(ref _deadline, Stopwatch.GetTimestamp() + (long)(milliseconds * (double)Stopwatch.Frequency / 1000));

        public void Close() => Volatile.Write(ref _deadline, long.MinValue);

        internal void Observe(ReadOnlySpan<byte> bytes, long offset, long timestamp, TextDecoderContext decoder)
        {
            if (timestamp < _startTime || timestamp > Volatile.Read(ref _deadline)) return;
            if (_base < 0)
            {
                _base = offset;
                pattern.PrimeText(decoder.PendingBytes());
            }
            End = offset + bytes.Length;
            if (pattern.MatchOffset is null && pattern.Feed(bytes)) _matched.TrySetResult();
        }
    }
}

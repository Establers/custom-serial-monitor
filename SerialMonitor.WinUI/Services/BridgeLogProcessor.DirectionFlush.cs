using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace SerialMonitor.WinUI.Services;

public sealed partial class BridgeLogProcessor
{
    // One parser, one outstanding direction change. A new session gets a
    // different reply channel, so a late reply cannot release its parser.
    internal sealed class DirectionFlush : IDisposable
    {
        private readonly BridgeLogProcessor _owner;
        private readonly CancellationToken _lifetime;
        private readonly CancellationTokenSource _stop;
        private readonly Timer _timer;
        private readonly TimeSpan _timeout;
        private long _started;
        private bool _armed;
        private bool _expired;

        // Only the background formatter completes this channel. Let the
        // parser resume there without another thread-pool round trip.
        private readonly Channel<Exception?> _reply = Channel.CreateBounded<Exception?>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = true
            });

        internal DirectionFlush(BridgeLogProcessor owner, CancellationToken lifetime, TimeSpan? timeout = null)
        {
            _owner = owner;
            _lifetime = lifetime;
            _timeout = timeout ?? FlushTimeout;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            using var flow = ExecutionContext.SuppressFlow();
            _timer = new Timer(CheckDeadline);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask WaitAsync()
        {
            _lifetime.ThrowIfCancellationRequested();
            bool expired;
            lock (_timer)
            {
                if (_expired) throw new TimeoutException("Bridge log flush timed out.");
                if (_started != 0) throw new InvalidOperationException("A bridge flush is already pending.");
                _started = Stopwatch.GetTimestamp();
                if (!_armed)
                {
                    _armed = true;
                    _timer.Change(_timeout, Timeout.InfiniteTimeSpan);
                }
            }
            try
            {
                var token = _stop.Token;
                await _owner._input.Writer.WriteAsync(new(null, this), token).ConfigureAwait(false);
                var error = await _reply.Reader.ReadAsync(token).ConfigureAwait(false);
                if (error is not null) ExceptionDispatchInfo.Throw(error);
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested && _stop.IsCancellationRequested)
            {
                throw new TimeoutException("Bridge log flush timed out.");
            }
            finally
            {
                lock (_timer)
                {
                    expired = _expired;
                    _started = 0;
                }
            }
            // A reply can race the cancellation callback after the timer
            // claimed this turn. Report that timeout on this turn only.
            if (expired) throw new TimeoutException("Bridge log flush timed out.");
        }

        // A timer tick is only a wake-up. Check the current request instead
        // of letting a callback queued for an earlier turn cancel a later one.
        private void CheckDeadline(object? state)
        {
            lock (_timer)
            {
                if (_started == 0 || _expired)
                {
                    _armed = false;
                    return;
                }
                var left = _timeout - Stopwatch.GetElapsedTime(_started);
                if (left > TimeSpan.Zero)
                {
                    _timer.Change(Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds)), Timeout.Infinite);
                    return;
                }
                _expired = true;
            }
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        internal void Complete(Exception? error) => _reply.Writer.TryWrite(error);

        public void Dispose()
        {
            lock (_timer)
            {
                _started = 0;
                _timer.Dispose();
            }
            _stop.Dispose();
        }
    }
}

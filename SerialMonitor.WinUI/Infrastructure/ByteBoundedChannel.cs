using System.Threading.Channels;

namespace SerialMonitor.WinUI.Infrastructure;

// Both RX stages serialize publication. A blocking write waits for the complete
// item's byte charge and one channel slot. TryWrite is used by bridge priority.
internal sealed class ByteBoundedChannel<T> : Channel<T>
{
    public ByteBoundedChannel(int maxItems, long maxBytes, Func<T, long> estimate, Action<T>? onRead = null,
        bool dedicatedReadWakeup = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var channel = Channel.CreateBounded<T>(new BoundedChannelOptions(maxItems)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true
        });
        var wakeup = dedicatedReadWakeup ? new ReceiveWakeup<T>(channel.Reader) : null;
        var writer = new BudgetWriter(channel, maxItems, maxBytes, estimate, wakeup);
        Writer = writer;
        Reader = new ReleasingChannelReader<T>(channel.Reader, onRead is null ? writer.Release : item =>
        {
            writer.Release(item);
            onRead(item);
        }, wakeup);
    }

    private sealed class BudgetWriter(Channel<T> channel, int maxItems, long maxBytes, Func<T, long> estimate,
        ReceiveWakeup<T>? wakeup) : ChannelWriter<T>
    {
        private readonly object _gate = wakeup?.Gate ?? new();
        private long _bytes;
        private bool _closed;
        private Exception? _error;
        private TaskCompletionSource? _capacityChanged;

        public override bool TryWrite(T item)
        {
            var size = estimate(item);
            lock (_gate) return TryAdmit(item, size);
        }

        private bool TryAdmit(T item, long size)
        {
            if (size > maxBytes - _bytes || !channel.Writer.TryWrite(item)) return false;
            _bytes += size;
            wakeup?.SignalData();
            return true;
        }

        public override async ValueTask WriteAsync(T item, CancellationToken cancellationToken = default)
        {
            var size = estimate(item);
            if (size > maxBytes) throw new ArgumentOutOfRangeException(nameof(item), "Item exceeds the queue byte limit.");
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_closed) throw new ChannelClosedException(_error);
                    if (TryAdmit(item, size)) return;
                    changed = CapacityChanged();
                }
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_error is not null) throw _error;
                    if (_closed) return false;
                    if (_bytes < maxBytes && channel.Reader.Count < maxItems) return true;
                    changed = CapacityChanged();
                }
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override bool TryComplete(Exception? error = null)
        {
            lock (_gate)
            {
                if (!channel.Writer.TryComplete(error)) return false;
                _closed = true;
                _error = error;
                wakeup?.Complete(error);
                SignalCapacityChanged();
                return true;
            }
        }

        public void Release(T item)
        {
            var size = estimate(item);
            lock (_gate)
            {
                _bytes -= size;
                SignalCapacityChanged();
            }
        }

        private Task CapacityChanged() =>
            (_capacityChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private void SignalCapacityChanged()
        {
            _capacityChanged?.TrySetResult();
            _capacityChanged = null;
        }
    }
}

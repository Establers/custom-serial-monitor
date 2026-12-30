using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class ReceiveCancellationTests
{
    [Fact]
    public async Task LateCancellationCannotRequestDeliveryForANewWait()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var previous = new CancellationTokenSource();
        using var current = new CancellationTokenSource();
        var channel = Channel.CreateBounded<int>(1);
        var wakeup = new ReceiveWakeup<int>(channel.Reader);
        try
        {
            var first = wakeup.WaitAsync(previous.Token).AsTask();
            previous.Cancel();
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => first.WaitAsync(timeout.Token));
            Assert.Equal(previous.Token, canceled.CancellationToken);

            var second = wakeup.WaitAsync(current.Token).AsTask();
            // The worker may have noticed cancellation before the old
            // callback acquired Gate. Deliver that callback after reuse.
            Assert.False(wakeup.TrySignalCancellation(previous.Token));
            Assert.False(second.IsCompleted);
            lock (wakeup.Gate)
            {
                Assert.True(channel.Writer.TryWrite(42));
                wakeup.SignalData();
            }
            Assert.True(await second.WaitAsync(timeout.Token));
            Assert.True(channel.Reader.TryRead(out var value));
            Assert.Equal(42, value);

            var third = wakeup.WaitAsync(current.Token).AsTask();
            current.Cancel();
            canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => third.WaitAsync(timeout.Token));
            Assert.Equal(current.Token, canceled.CancellationToken);
        }
        finally
        {
            channel.Writer.TryComplete();
            lock (wakeup.Gate) wakeup.Complete(null);
        }
    }
}

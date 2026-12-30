using System.Reflection;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class ReceiveWakeupBacklogTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // Model a primary worker which has been started but is off CPU. No need
    // to change process scheduling, block a pool thread or win a timing race.
    private static ReceiveWakeup<int> DelayedWorker(ChannelReader<int> reader)
    {
        var signal = new ReceiveWakeup<int>(reader);
        typeof(ReceiveWakeup<int>).GetField("_started", Private)!.SetValue(signal, true);
        return signal;
    }

    [Fact]
    public async Task MoreDataCanReleaseADelayedReaderWithoutThePrimaryWorker()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var channel = Channel.CreateBounded<int>(8);
        var signal = DelayedWorker(channel.Reader);
        var waiting = signal.WaitAsync(token).AsTask();
        lock (signal.Gate)
        {
            Assert.True(channel.Writer.TryWrite(1));
            signal.SignalData();
        }
        await Task.Delay(10, token);
        // A single input must not start a timer or a competing delivery.
        Assert.False(waiting.IsCompleted);

        lock (signal.Gate)
        {
            for (int i = 2; i <= 8; i++)
            {
                Assert.True(channel.Writer.TryWrite(i));
                signal.SignalData();
            }
        }
        Assert.True(await waiting.WaitAsync(token));
        for (int i = 1; i <= 8; i++)
        {
            Assert.True(channel.Reader.TryRead(out int value));
            Assert.Equal(i, value);
        }
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task LateBackupCannotClaimAnUnrelatedFreshWait()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var channel = Channel.CreateBounded<int>(2);
        var signal = DelayedWorker(channel.Reader);
        var deliver = typeof(ReceiveWakeup<int>).GetMethod("DeliverNext", Private)!
            .CreateDelegate<Func<bool, bool>>(signal);

        var first = signal.WaitAsync(timeout.Token).AsTask();
        lock (signal.Gate)
        {
            Assert.True(channel.Writer.TryWrite(1));
            signal.SignalData();
        }
        await Task.Delay(10, timeout.Token);
        Task<bool> second;
        lock (signal.Gate)
        {
            // Hold Gate until the primary has won and a different wait is
            // ready. The previously scheduled item cannot take this one.
            Assert.True(channel.Writer.TryWrite(2));
            signal.SignalData();
            Assert.True(deliver(false));
            Assert.True(channel.Reader.TryRead(out _));
            Assert.True(channel.Reader.TryRead(out _));
            typeof(ReceiveWakeup<int>).GetField("_delivering", Private)!.SetValue(signal, false);
            second = signal.WaitAsync(timeout.Token).AsTask();
            Assert.True(channel.Writer.TryWrite(3));
            signal.SignalData();
            Assert.False(deliver(true));
            Assert.False(second.IsCompleted);
        }
        Assert.True(await first);
        Assert.True(deliver(false));
        Assert.True(await second);
        Assert.True(channel.Reader.TryRead(out var value));
        Assert.Equal(3, value);
    }
}

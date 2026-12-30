using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class ReceiveWakeupTests
{
    private static ByteBoundedChannel<int> Create() =>
        new(2, 4, count => count, dedicatedReadWakeup: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingConsumerRunsOffTheProducerAndReleasesByteCredit(bool readDirectly)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var channel = Create();
        var producer = Thread.CurrentThread;
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Consume()
        {
            if (readDirectly) Assert.Equal(4, await channel.Reader.ReadAsync(token).ConfigureAwait(false));
            else
            {
                Assert.True(await channel.Reader.WaitToReadAsync(token).ConfigureAwait(false));
                Assert.True(channel.Reader.TryRead(out var first));
                Assert.Equal(4, first);
            }
            entered.TrySetResult(Thread.CurrentThread);
            resume.Wait(token);
        }

        var consumer = Consume();
        try
        {
            Assert.True(channel.Writer.TryWrite(4));
            var worker = await entered.Task.WaitAsync(token);
            Assert.NotSame(producer, worker);
            Assert.False(worker.IsThreadPoolThread);
            Assert.True(channel.Writer.TryWrite(3));
            Assert.False(channel.Writer.TryWrite(2));
            Assert.True(channel.Writer.TryWrite(1));
            Assert.True(channel.Writer.TryComplete());
            resume.Set();
            // The consumer may complete inline on the delivery thread.
            // Join from a distinct thread so we never wait on ourselves.
            Assert.True(await Task.Run(() => worker.Join(TimeSpan.FromSeconds(3)), token));
            await consumer.WaitAsync(token);
            Assert.Equal(3, await channel.Reader.ReadAsync(token));
            Assert.Equal(1, await channel.Reader.ReadAsync(token));
            Assert.False(await channel.Reader.WaitToReadAsync(token));
            await channel.Reader.Completion.WaitAsync(token);
        }
        finally
        {
            resume.Set();
            channel.Writer.TryComplete();
        }
    }

    [Fact]
    public async Task CancellationAndDataRacesDoNotLoseBytesOrStrandTheNextWait()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var channel = Create();
        try
        {
            for (int i = 0; i < 500; i++)
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pending = channel.Reader.WaitToReadAsync(cancel.Token).AsTask();
                if ((i & 1) == 0) cancel.Cancel();
                Assert.True(channel.Writer.TryWrite(3));
                if ((i & 1) != 0) cancel.Cancel();
                try { Assert.True(await pending.WaitAsync(token)); }
                catch (OperationCanceledException ex) { Assert.Equal(cancel.Token, ex.CancellationToken); }
                Assert.Equal(3, await channel.Reader.ReadAsync(token));
            }
            using var idle = new CancellationTokenSource();
            var read = channel.Reader.ReadAsync(idle.Token).AsTask();
            idle.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(token));
            var final = channel.Reader.WaitToReadAsync(token);
            channel.Writer.Complete();
            Assert.False(await final);
        }
        finally { channel.Writer.TryComplete(); }
    }

    [Fact]
    public async Task CompletionWhileIdleLeavesNoPortWorkerOrSenderContext()
    {
        var token = TestContext.Current.CancellationToken;
        var ambient = new AsyncLocal<object?>();
        var stamp = new object();
        var channel = Create();
        async Task<(Thread Thread, object? Ambient)> Next()
        {
            await channel.Reader.ReadAsync(token).ConfigureAwait(false);
            return (Thread.CurrentThread, ambient.Value);
        }
        try
        {
            ambient.Value = stamp;
            var first = Next();
            ambient.Value = null;
            channel.Writer.TryWrite(1);
            var a = await first.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Same(stamp, a.Ambient);
            var second = Next();
            channel.Writer.TryWrite(1);
            var b = await second.WaitAsync(TimeSpan.FromSeconds(5), token);
            // The backup can win if the first callback has not yet unwound.
            Assert.False(a.Thread.IsThreadPoolThread);
            Assert.Null(b.Ambient);
            channel.Writer.Complete();
            Assert.True(await Task.Run(() => a.Thread.Join(TimeSpan.FromSeconds(3)), token));
        }
        finally { channel.Writer.TryComplete(); }
    }

    [Theory]
    [InlineData("data")]
    [InlineData("cancel")]
    [InlineData("close")]
    public async Task ReentrantWaitDoesNotDependOnItsOwnContinuationReturning(string action)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var cancel = new CancellationTokenSource();
        var channel = Create();
        var nested = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        async Task Consume()
        {
            await channel.Reader.ReadAsync(token).ConfigureAwait(false);
            nested.TrySetResult(channel.Reader.WaitToReadAsync(cancel.Token).AsTask());
            resume.Wait(token);
        }

        var consumer = Consume();
        try
        {
            Assert.True(channel.Writer.TryWrite(1));
            var waiting = await nested.Task.WaitAsync(token);
            if (action == "cancel")
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(token));
                Assert.True(waiting.IsCanceled);
            }
            else
            {
                if (action == "data") Assert.True(channel.Writer.TryWrite(2));
                else channel.Writer.Complete();
                Assert.Equal(action == "data", await waiting.WaitAsync(token));
            }
        }
        finally
        {
            resume.Set();
            channel.Writer.TryComplete();
            await consumer.WaitAsync(token);
        }
    }

    [Fact]
    public async Task FailureWakesPendingReaderAndPreservesTheOriginalError()
    {
        var token = TestContext.Current.CancellationToken;
        var channel = Create();
        var waiting = channel.Reader.WaitToReadAsync(token).AsTask();
        var error = new IOException("port closed");
        channel.Writer.Complete(error);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), token)));
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => channel.Reader.Completion));
    }
}

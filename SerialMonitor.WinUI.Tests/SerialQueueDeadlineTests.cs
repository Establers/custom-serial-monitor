using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialQueueDeadlineTests
{
    [Fact]
    public async Task CancelHeadMiddleAndTailThenAppendAndReuseTheEmptyQueue()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var sent = new List<byte>();
        using var queue = new SerialWriteQueue((bytes, ct) =>
        {
            if (bytes.Span[0] == 0)
            {
                entered.Set();
                resume.Wait(ct);
            }
            sent.Add(bytes.Span[0]);
        });
        var active = queue.Enqueue(new byte[] { 0 }, token).AsTask();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var backlog = new List<Task>();
        try
        {
            entered.Wait(token);
            for (byte i = 1; i <= 7; i++)
                backlog.Add(queue.Enqueue(new byte[] { i }, i % 2 == 1 ? cancel.Token : token).AsTask());
            cancel.Cancel();
            Assert.Equal(4, queue.PendingBytes);
            Assert.Equal(4, queue.Snapshot().Count);
            Assert.All(backlog.Where((_, i) => i % 2 == 0), task => Assert.True(task.IsCanceled));
            backlog.Add(queue.Enqueue(new byte[] { 8 }, token).AsTask());
        }
        finally { resume.Set(); }
        await active.WaitAsync(token);
        await Task.WhenAll(backlog.Where(t => !t.IsCanceled)).WaitAsync(token);
        for (byte i = 9; i < 41; i++) await queue.Enqueue(new byte[] { i }, token);
        Assert.Equal(new byte[] { 0, 2, 4, 6, 8 }.Concat(Enumerable.Range(9, 32).Select(x => (byte)x)), sent);
        Assert.Equal(0, queue.Snapshot().Count);
        Assert.Equal(0, queue.PendingBytes);
    }

    [Fact]
    public async Task IdleSenderReleasesItsLastBufferWithoutAnotherWrite()
    {
        var token = TestContext.Current.CancellationToken;
        using var queue = new SerialWriteQueue(static (_, _) => { });
        var (completed, payload) = SendOnce(queue, token);
        await completed.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(0, queue.PendingBytes);

        // Completion can race the sender returning to its blocking wait.
        for (int i = 0; i < 10 && payload.IsAlive; i++)
        {
            await Task.Delay(20, token);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }
        Assert.False(payload.IsAlive);
        GC.KeepAlive(queue);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (Task Completed, WeakReference Payload) SendOnce(SerialWriteQueue queue, CancellationToken token)
    {
        var bytes = new byte[1024 * 1024];
        return (queue.Enqueue(bytes, token).AsTask(), new WeakReference(bytes));
    }

    [Fact]
    public async Task AnEarlierCanceledDeadlineCannotStrandLaterRequests()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var gate = new SemaphoreSlim(0, 1);
        var sent = new List<byte>();
        using var queue = new SerialWriteQueue((bytes, _) => sent.Add(bytes.Span[0]), gate);
        var first = queue.Enqueue(new byte[] { 1 }, token).AsTask();
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var early = SerialQueueWait.Begin(TimeSpan.FromMilliseconds(150)).DispatchAsync(
                ct => queue.Enqueue(new byte[] { 2 }, ct).AsTask(), cancel.Token);
            var next = SerialQueueWait.Begin(TimeSpan.FromMilliseconds(550)).DispatchAsync(
                ct => queue.Enqueue(new byte[] { 3 }, ct).AsTask(), token);
            var last = queue.Enqueue(new byte[] { 4 }, token).AsTask();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => early.WaitAsync(token));
            await Assert.ThrowsAsync<SerialQueueExpiredException>(() => next.WaitAsync(token));
            Assert.Equal(2, queue.PendingBytes);
            Assert.False(first.IsCompleted);
            Assert.False(last.IsCompleted);
            gate.Release();
            await Task.WhenAll(first, last).WaitAsync(token);
            Assert.Equal(new byte[] { 1, 4 }, sent);
            Assert.Equal(0, queue.Snapshot().Count);
        }
        finally { if (!first.IsCompleted) deadline.Cancel(); }
    }

    [Fact]
    public async Task EarlyWakeAfterAnEmptyQueueDoesNotExpireNewerTraffic()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var gate = new SemaphoreSlim(0, 1);
        using var queue = new SerialWriteQueue((_, _) => { }, gate);
        try
        {
            var first = queue.Enqueue(new byte[] { 1 }, token).AsTask();
            using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
            var early = SerialQueueWait.Begin(TimeSpan.FromMilliseconds(250)).DispatchAsync(
                ct => queue.Enqueue(new byte[] { 2 }, ct).AsTask(), canceled.Token);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => early.WaitAsync(token));
            gate.Release();
            await first.WaitAsync(token);
            await gate.WaitAsync(token);
            var active = queue.Enqueue(new byte[] { 3 }, token).AsTask();
            var later = queue.Enqueue(new byte[] { 4 }, token).AsTask();
            await Task.Delay(400, token);
            Assert.Equal(2, queue.PendingBytes);
            gate.Release();
            await Task.WhenAll(active, later).WaitAsync(token);
        }
        finally { timeout.Cancel(); }
    }

    [Fact]
    public async Task SenderContextIsNotReusedForOtherWrites()
    {
        var caller = new AsyncLocal<object?>();
        var captured = new List<bool>();
        using var queue = new SerialWriteQueue((_, _) => captured.Add(caller.Value is not null));
        var token = TestContext.Current.CancellationToken;
        caller.Value = new object();
        await queue.Enqueue(new byte[] { 1 }, token);
        Assert.NotNull(caller.Value);
        caller.Value = null;
        await queue.Enqueue(new byte[] { 2 }, token);
        Assert.Equal(new[] { false, false }, captured);
    }

    [Fact]
    public async Task CancelingAFullBacklogRestoresAllCapacityWithoutSubmittingIt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var gate = new SemaphoreSlim(0, 1);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
        int writes = 0;
        using var queue = new SerialWriteQueue((bytes, _) => writes += bytes.Length, gate);
        try
        {
            var active = queue.Enqueue(new byte[] { 1 }, token).AsTask();
            var backlog = Enumerable.Range(1, SerialWriteQueue.MaxRequests - 1)
                .Select(_ => queue.Enqueue(new byte[64], canceled.Token).AsTask()).ToArray();
            canceled.Cancel();
            Assert.All(backlog, t => Assert.True(t.IsCanceled));
            Assert.Equal(1, queue.PendingBytes);
            var fresh = queue.Enqueue(new byte[] { 2 }, token).AsTask();
            gate.Release();
            await Task.WhenAll(active, fresh).WaitAsync(token);
            Assert.Equal(2, writes);
            Assert.Equal(0, queue.PendingBytes);
        }
        finally { timeout.Cancel(); }
    }
}

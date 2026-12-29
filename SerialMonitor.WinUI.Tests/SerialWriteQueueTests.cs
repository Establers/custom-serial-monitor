using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialWriteQueueTests
{
    [Fact]
    public async Task BlockedWriterPreservesOrderAndSkipsCanceledItems()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var writes = new List<byte>();
        using var queue = new SerialWriteQueue((payload, token) =>
        {
            entered.TrySetResult();
            release.Wait(token);
            writes.Add(payload.Span[0]);
        });
        var first = queue.Enqueue(new byte[] { 1 }, deadline.Token).AsTask();
        await entered.Task.WaitAsync(deadline.Token);
        var second = queue.Enqueue(new byte[] { 2 }, canceled.Token).AsTask();
        var third = queue.Enqueue(new byte[] { 3 }, deadline.Token).AsTask();
        try
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(deadline.Token));
            Assert.False(first.IsCompleted);
            Assert.False(third.IsCompleted);
            Assert.Throws<SerialQueueFullException>(() =>
                { _ = queue.Enqueue(new byte[SerialWriteQueue.MaxBytes], deadline.Token); });
        }
        finally { release.Set(); }
        await Task.WhenAll(first, third).WaitAsync(deadline.Token);
        Assert.Equal(new byte[] { 1, 3 }, writes);
        Assert.Equal(0, queue.PendingBytes);
    }

    [Fact]
    public async Task ItemLimitIncludesActiveWriteAndTimeoutDoesNotReplayPrefix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var queue = new SerialWriteQueue((bytes, token) =>
        {
            release.Wait(token);
            if (++calls == 1) throw new SerialWriteTimeoutException(1, bytes.Length);
        });
        var tasks = Enumerable.Range(0, SerialWriteQueue.MaxRequests)
            .Select(_ => queue.Enqueue(new byte[4], deadline.Token).AsTask()).ToArray();
        try
        {
            Assert.Throws<SerialQueueFullException>(() => { _ = queue.Enqueue(new byte[4], deadline.Token); });
            Assert.Equal(SerialWriteQueue.MaxRequests * 4, queue.PendingBytes);
        }
        finally { release.Set(); }
        var error = await Assert.ThrowsAsync<SerialWriteTimeoutException>(() => tasks[0]);
        Assert.Equal(1, error.Written);
        await Task.WhenAll(tasks.Skip(1)).WaitAsync(deadline.Token);
        Assert.Equal(SerialWriteQueue.MaxRequests, calls);
    }
}

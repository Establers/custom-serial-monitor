using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialWriteQueueTests
{
    [Fact]
    public async Task OldestIncludesTimeSpentInTheBridgeBeforePhysicalAdmission()
    {
        var token = TestContext.Current.CancellationToken;
        var start = System.Diagnostics.Stopwatch.GetTimestamp() - 5 * System.Diagnostics.Stopwatch.Frequency;
        var wait = new SerialQueueWait(start, TimeSpan.FromSeconds(30));
        using var gate = new SemaphoreSlim(0, 1);
        using var queue = new SerialWriteQueue((_, _) => { }, gate);
        var first = queue.Enqueue(new byte[] { 1 }, token).AsTask();
        var second = wait.DispatchAsync(ct => queue.Enqueue(new byte[] { 2 }, ct).AsTask(), token);
        try
        {
            Assert.Equal(2, queue.Snapshot().Count);
            Assert.True(queue.Snapshot().Oldest >= TimeSpan.FromSeconds(5));
        }
        finally { gate.Release(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(TimeSpan.Zero, queue.Snapshot().Oldest);
    }

    [Fact]
    public async Task CancellationBetweenPartsPreservesThePrefixEvenIfLinkedTokenIsLate()
    {
        using var source = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ledger = new SerialTxLedger();
        ledger.Connected(1);
        int calls = 0;
        SerialWriteQueue? writer = null;
        using var queue = new SerialWriteQueue((buffer, token) =>
            Win32SerialTransport.WriteInParts(buffer, 4, (part, _) =>
            {
                writer!.CheckActiveCancellation();
                calls++;
                source.Cancel();
                return part.Length;
            }, token), ledger: ledger, generation: 1);
        writer = queue;
        var write = queue.Enqueue(new byte[8], deadline.Token, new(source.Token, default, default));
        var error = await Assert.ThrowsAsync<SerialWriteInterruptedException>(() => write.AsTask().WaitAsync(deadline.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(4, error.Written);
        Assert.Equal(4, ledger.Written);
        Assert.True(ledger.Held);
        Assert.Equal(1, calls);
    }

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
            Assert.Equal(2, queue.Snapshot().Count);
            Assert.Equal(2, queue.PendingBytes);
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
    public async Task StaleWaitingItemExpiresWithoutCancelingTheActiveWrite()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<byte>();
        using var queue = new SerialWriteQueue((bytes, ct) =>
        {
            entered.TrySetResult();
            release.Wait(ct);
            writes.Add(bytes.Span[0]);
        }, maxWait: TimeSpan.FromMilliseconds(500));
        var active = queue.Enqueue(new byte[] { 1 }, token).AsTask();
        await entered.Task.WaitAsync(token);
        try
        {
            var waiting = queue.Enqueue(new byte[] { 2 }, token).AsTask();
            await Assert.ThrowsAsync<SerialQueueExpiredException>(() => waiting.WaitAsync(token));
            Assert.False(active.IsCompleted);
            Assert.Equal(1, queue.PendingBytes);
        }
        finally { release.Set(); }
        await active.WaitAsync(token);
        await queue.Enqueue(new byte[] { 3 }, token);
        Assert.Equal(new byte[] { 1, 3 }, writes);
    }

    [Fact]
    public async Task ItemLimitIncludesActiveWriteAndPartialTimeoutPreventsEveryFollowingWrite()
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
        foreach (var task in tasks.Skip(1))
            await Assert.ThrowsAsync<SerialTxBlockedException>(() => task.WaitAsync(deadline.Token));
        Assert.Equal(1, calls);
        Assert.Equal(0, queue.PendingBytes);
        Assert.NotNull(queue.Snapshot().Hold);
        Assert.Throws<SerialTxBlockedException>(() => { _ = queue.Enqueue(new byte[1], deadline.Token); });
    }

    [Fact]
    public async Task CanceledWaiterImmediatelyReleasesBytesAndItemCreditDuringCtsStall()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var release = new ManualResetEventSlim();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        int calls = 0;
        using var queue = new SerialWriteQueue((_, token) => { release.Wait(token); calls++; });
        var first = queue.Enqueue(new byte[1], deadline.Token).AsTask();
        var large = new byte[SerialWriteQueue.MaxBytes - 1];
        var waiting = queue.Enqueue(large, cancel.Token).AsTask();
        try
        {
            Assert.Throws<SerialQueueFullException>(() => { _ = queue.Enqueue(new byte[1], deadline.Token); });
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(1, queue.PendingBytes);
            var replacement = queue.Enqueue(large, deadline.Token).AsTask();
            Assert.Equal(SerialWriteQueue.MaxBytes, queue.Snapshot().PeakBytes);
            release.Set();
            await Task.WhenAll(first, replacement).WaitAsync(deadline.Token);
            Assert.Equal(2, calls);
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterACompletedPartAccountsForThePrefixOnlyOnce(bool shortCompletion)
    {
        using var cancel = new CancellationTokenSource();
        var ledger = new SerialTxLedger();
        ledger.Connected(1);
        var calls = 0;
        using var queue = new SerialWriteQueue((bytes, token) =>
            Win32SerialTransport.WriteInParts(bytes, 4, (part, _) =>
            {
                calls++;
                cancel.Cancel();
                return shortCompletion ? 2 : part.Length;
            }, token), ledger: ledger, generation: 1);
        var error = await Assert.ThrowsAsync<SerialWriteInterruptedException>(() =>
            queue.Enqueue(new byte[12], cancel.Token).AsTask());
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.False(error.Uncertain);
        Assert.Equal(1, calls);
        Assert.Equal(shortCompletion ? 2 : 4, ledger.Written);
        Assert.True(ledger.Held);
        Assert.Throws<SerialTxBlockedException>(() => { _ = queue.Enqueue(new byte[1], TestContext.Current.CancellationToken); });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UnknownNativeCompletionBlocksEvenWithoutAConfirmedPrefix(int completed)
    {
        var ledger = new SerialTxLedger();
        ledger.Connected(17);
        int calls = 0;
        using var queue = new SerialWriteQueue((bytes, token) =>
            Win32SerialTransport.WriteInParts(bytes, 4, (part, _) =>
            {
                if (calls++ == completed)
                    throw new Win32SerialIo.UnconfirmedWriteException(new OperationCanceledException());
                return part.Length;
            }, token), ledger: ledger, generation: 17);
        var error = await Assert.ThrowsAsync<SerialWriteInterruptedException>(() =>
            queue.Enqueue(new byte[12], TestContext.Current.CancellationToken).AsTask());
        Assert.True(error.Uncertain);
        Assert.Equal(4 * completed, ledger.Written);
        Assert.True(ledger.Held);
        Assert.NotNull(queue.Snapshot().Hold);
        Assert.Equal(completed + 1, calls);
    }

    [Fact]
    public async Task ConfirmedZeroTimeoutAllowsNextRequestAndClearsTransientError()
    {
        int calls = 0;
        var ledger = new SerialTxLedger();
        ledger.Connected(3);
        using var queue = new SerialWriteQueue((bytes, token) =>
            Win32SerialTransport.WriteInParts(bytes, 4, (part, _) => calls++ == 0 ? 0 : part.Length, token),
            ledger: ledger, generation: 3);
        var token = TestContext.Current.CancellationToken;
        var failure = await Assert.ThrowsAsync<SerialWriteTimeoutException>(() => queue.Enqueue(new byte[4], token).AsTask());
        Assert.Same(failure, ledger.Issue);
        Assert.False(ledger.Held);
        Assert.Equal(0, ledger.Written);
        await queue.Enqueue(new byte[3], token);
        Assert.Equal(3, ledger.Written);
        Assert.Null(ledger.Issue);
        Assert.True(ledger.TakeRecovery(3));
        Assert.False(ledger.TakeRecovery(3));
    }
}

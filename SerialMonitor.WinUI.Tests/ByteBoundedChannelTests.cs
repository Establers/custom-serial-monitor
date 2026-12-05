using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class ByteBoundedChannelTests
{
    [Theory]
    [InlineData(RxDisplayMode.Terminal)]
    [InlineData(RxDisplayMode.Hex)]
    public async Task OversizedSourceChunkStreamsInOrderThroughTheBoundedLogQueue(RxDisplayMode mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var input = Channel.CreateUnbounded<ReceivedByteChunk>();
        var bytes = new byte[8 * 1024 * 1024];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)('A' + i % 23);
        var chunk = new ReceivedByteChunk(bytes, System.Diagnostics.Stopwatch.GetTimestamp(), endsAtNativeIdleBoundary: true);
        input.Writer.TryWrite(chunk);
        input.Writer.Complete();
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(mode, 10);
        await pipeline.StartAsync(input.Reader, new() { Encoding = RxEncodingMode.Hex }, deadline.Token);
        var consumed = 0;
        await foreach (var line in pipeline.Logs.ReadAllAsync(deadline.Token))
        {
            if (line.RawBytes is not { Length: > 0 } segment) continue;
            Assert.Equal(chunk.ReceivedAt, line.Timestamp);
            Assert.True(bytes.AsSpan(consumed, segment.Length).SequenceEqual(segment));
            consumed += segment.Length;
        }
        await pipeline.DrainAsync(deadline.Token);
        Assert.Equal(bytes.Length, consumed);
    }

    [Fact]
    public async Task WriteWaitsForEnoughBytesAndPreservesOrder()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue = new ByteBoundedChannel<string>(10, 8, item => item.Length);
        queue.Writer.TryWrite("12");
        queue.Writer.TryWrite("345678");
        var waiting = queue.Writer.WriteAsync("abcd", deadline.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal("12", await queue.Reader.ReadAsync(deadline.Token));
        Assert.False(waiting.IsCompleted);
        Assert.True(queue.Reader.TryPeek(out var peek));
        Assert.Equal("345678", peek);
        Assert.False(queue.Writer.TryWrite("abc"));
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Equal("345678", second);
        await waiting;
        queue.Writer.Complete();
        Assert.Equal("abcd", await queue.Reader.ReadAsync(deadline.Token));
        await queue.Reader.Completion.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task CancellationAndCompletionWakeWritersWithUndrainedItems()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue = new ByteBoundedChannel<string>(10, 4, item => item.Length);
        Assert.True(queue.Writer.TryWrite("full"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var canceled = queue.Writer.WriteAsync("a", cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        var blocked = queue.Writer.WriteAsync("b", deadline.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        var writable = queue.Writer.WaitToWriteAsync(deadline.Token);
        queue.Writer.Complete();
        await Assert.ThrowsAsync<ChannelClosedException>(() => blocked);
        Assert.False(await writable);
        Assert.Equal("full", await queue.Reader.ReadAsync(deadline.Token));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task OversizeDoesNotWaitAndReadAllReturnsCredit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue = new ByteBoundedChannel<string>(1, 8, item => item.Length);
        Assert.False(queue.Writer.TryWrite("oversized"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.Writer.WriteAsync("oversized", deadline.Token).AsTask());
        Assert.True(queue.Writer.TryWrite("first"));
        var blocked = queue.Writer.WriteAsync("two", deadline.Token);
        Assert.False(blocked.IsCompleted);
        await using var reader = queue.Reader.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("first", reader.Current);
        await blocked;
        queue.Writer.Complete();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("two", reader.Current);
        Assert.False(await reader.MoveNextAsync());
    }
}

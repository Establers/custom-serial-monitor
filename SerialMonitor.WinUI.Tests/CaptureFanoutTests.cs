using System.Runtime.InteropServices;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Tests;

public sealed class CaptureFanoutTests
{
    [Fact]
    public void MetadataOnlySnapshotsStayValidAfterRentalReturnAndMutableMemoryAccess()
    {
        using var input = ReceivedByteChunk.Rent([1, 2, 3], 0, true, 1, firstObserved: 42, followsOverrun: true);
        var capture = new ReceivedByteChunk.CaptureBuffer(input.Memory, 3);
        var a = input.Snapshot(55, capture);
        var b = input.Snapshot(55, capture);
        var c = input.Snapshot(55, capture);
        Assert.Equal(3, a.Length);
        Assert.Equal(42, b.FirstObserved);
        Assert.Equal(55, b.BacklogSince);
        Assert.Equal(input.ReceivedAt, c.ReceivedAt);
        Assert.True(c.FollowsOverrun);
        Assert.True(c.EndsAtNativeIdleBoundary);

        Assert.True(MemoryMarshal.TryGetArray(a.Memory, out var aBytes));
        aBytes[0] = 99;
        Assert.Equal(1, input.Memory.Span[0]);
        input.Dispose();
        b.Bytes[1] = 77;
        c.Dispose();
        Assert.Equal(new byte[] { 1, 2, 3 }, c.Bytes);
        Assert.Equal(new byte[] { 99, 2, 3 }, a.Bytes);
        Assert.Equal(new byte[] { 1, 77, 3 }, b.Memory.ToArray());
        Assert.Same(aBytes.Array, a.Bytes);
    }

    [Fact]
    public async Task ConcurrentFirstAccessHasOneArrayPerRecipient()
    {
        var token = TestContext.Current.CancellationToken;
        var bytes = new byte[4096];
        var source = ReceivedByteChunk.Capture(bytes);
        var capture = new ReceivedByteChunk.CaptureBuffer(source.Memory, 16);
        var readers = Enumerable.Range(0, 16).Select(_ => source.Snapshot(0, capture)).ToArray();
        Array.Fill(bytes, (byte)0xAA);
        await Parallel.ForEachAsync(Enumerable.Range(0, 128), token, (index, _) =>
        {
            int i = index % readers.Length;
            var target = readers[i];
            Assert.True(MemoryMarshal.TryGetArray(target.Memory, out var segment));
            Assert.Same(segment.Array, target.Bytes);
            target.Bytes[i] = 1;
            return ValueTask.CompletedTask;
        });
        for (int i = 0; i < readers.Length; i++)
        {
            Assert.Equal(1, readers[i].Bytes[i]);
            Assert.Equal(1, readers[i].Bytes.Sum(b => b));
        }
    }
}

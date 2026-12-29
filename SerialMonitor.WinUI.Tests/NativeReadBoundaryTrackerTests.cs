using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class NativeReadBoundaryTrackerTests
{
    [Theory]
    [InlineData(11, true, false, true, false)]
    [InlineData(32, true, false, false, false)]
    [InlineData(11, true, true, false, true)]
    [InlineData(11, false, false, false, false)]
    [InlineData(32, true, true, false, false)]
    public void ReadLengthTimeoutAndLineErrorsDetermineBoundary(int count, bool idle, bool error,
        bool boundary, bool suppressed)
    {
        var read = NativeReadCompletion.FromRead(new byte[32], count, 131, idle, error);
        Assert.Equal(count, read.Bytes.Length);
        Assert.Equal(131, read.CompletedTimestamp);
        Assert.Equal(boundary, read.EndsAtNativeIdleBoundary);
        Assert.Equal(suppressed, read.BoundarySuppressedByLineError);
    }

    [Fact]
    public void RetainedCaptureNeverAliasesRecycledParserMemory()
    {
        var bytes = new byte[] { 0, 0xFF, 1, 2, 3 };
        var chunk = ReceivedByteChunk.Rent(bytes, 555, true, 99);
        var snapshot = chunk.Snapshot();
        Assert.Equal(5, chunk.Memory.Length);
        Assert.Equal(99, chunk.StreamOffset);
        chunk.Dispose();
        chunk.Dispose();
        for (int i = 0; i < 256; i++)
        {
            using var reused = ReceivedByteChunk.Rent(new byte[5], 666, false, i);
            Assert.Equal(bytes, snapshot.Bytes);
        }
        Assert.Null(snapshot.StreamOffset);
        Assert.Equal(555, snapshot.ReceivedTimestamp);
        Assert.True(snapshot.EndsAtNativeIdleBoundary);
    }
}

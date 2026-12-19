using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermRestoreBufferTests
{
    [Fact]
    public void ABacklogIsCopiedOnceInBoundedWritesWithoutAStringPerGroup()
    {
        var rows = Enumerable.Range(1, 8600)
            .Select(i => new LogTextBatch($"{i} {new string('A', 80)}\r\n", 0, 1, i)).ToArray();
        using var buffer = new XtermRestoreBuffer(256 * 1024);
        var expected = string.Concat(rows.Select(row => row.AppendedText));
        buffer.Pack(rows, 2000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        int offset = 0, read = 0, groups = 0;
        while (read < rows.Length)
        {
            var group = buffer.Pack(rows.AsSpan(read), 2000);
            if (group.Batches is < 1 or > 2000 || group.Lines != group.Batches ||
                !buffer.Characters[..buffer.Length].SequenceEqual(expected.AsSpan(offset, group.TextLength)))
                throw new InvalidOperationException("Invalid restore group.");
            read += group.Batches;
            offset += group.TextLength;
            groups++;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected.Length, offset);
        Assert.Equal(5, groups);
        Assert.InRange(allocated, 0, 4096);
    }

    [Fact]
    public void MergeStopsBeforeTrimAndAppliesTheLastRetentionBoundaryAfterAllText()
    {
        using var buffer = new XtermRestoreBuffer(100);
        LogTextBatch[] rows = [
            new("한글😀\r\n", 10, 1, 1, 5), new("\0two\r\n", 2, 1, 2, 8),
            new("three\r\n", 0, 1, 3), new("", 20, 0, 3, 12), new("tail", 0, 1, 4)
        ];
        var group = buffer.Pack(rows, 10);
        Assert.Equal(3, group.Batches);
        Assert.Equal(3, group.Lines);
        var text = string.Concat(rows.Take(3).Select(r => r.AppendedText));
        Assert.Equal(text.Length, group.TextLength);
        Assert.Equal(text + "\x1b]779;8\a", buffer.ToString());
        Assert.Equal(0, buffer.Pack(rows.AsSpan(3), 10).Batches);
    }

    [Fact]
    public void LimitsPhysicalLinesAndReservesMarkerSpaceWithoutSplittingRows()
    {
        using var buffer = new XtermRestoreBuffer(20);
        LogTextBatch[] rows = [
            new("a\nb\n", 0, 1, 1), new("c\n", 0, 1, 2), new("12345678\n", 1, 1, 3, 99)
        ];
        Assert.Equal(1, buffer.Pack(rows, 2).Batches);
        Assert.Equal("a\nb\n", buffer.ToString());
        Assert.Equal(2, buffer.Pack(rows, 10).Batches);
        Assert.Equal("a\nb\nc\n", buffer.ToString());
        Assert.Equal(0, buffer.Pack([new(new string('x', 50), 0, 1, 4)], 1).Batches);
    }
}

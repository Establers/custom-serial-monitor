using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermLogTextBatchCoalescerTests
{
    [Fact]
    public void RestoreMergesOnceAndPreservesTheOriginalForASingleBatch()
    {
        var batches = Enumerable.Range(1, 100)
            .Select(i => new LogTextBatch(new string('X', 2000), 0, 10, 10L * i)).ToArray();
        var single = Assert.Single(XtermLogTextBatchCoalescer.Coalesce(batches[..1], 2000, 256 * 1024));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var merged = XtermLogTextBatchCoalescer.Coalesce(batches, 2000, 256 * 1024);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(200_000, Assert.Single(merged).AppendedText.Length);
        Assert.InRange(allocated, 400_000, 430_000);
        Assert.Same(batches[0], single);
    }

    [Fact]
    public void Coalesce_PreservesTheLatestRetentionBoundaryIncludingTrimOnlyBatches()
    {
        var result = XtermLogTextBatchCoalescer.Coalesce([
            new("first", 10, 1, 1, 5), new("second", 0, 1, 2), new("", 20, 0, 2, 12)
        ], 100, 1000);
        Assert.Equal(2, result.Length);
        var batch = result[0];
        Assert.Equal("firstsecond", batch.AppendedText);
        Assert.Equal(5, batch.FirstRetainedLineId);
        Assert.Equal(12, result[1].FirstRetainedLineId);
        Assert.True(result[1].IsPrefixTrimOnly);
        Assert.Equal(30, result.Sum(item => item.TrimCharacterCount));
    }

    [Fact]
    public void Coalesce_MergesThousandsOfSmallRestoreBatchesWithinTransportBounds()
    {
        var input = Enumerable.Range(1, 5_000)
            .Select(index => new LogTextBatch($"line {index}\n", index % 2, 1, index))
            .ToArray();

        var result = XtermLogTextBatchCoalescer.Coalesce(
            input,
            maxLineCount: 2_000,
            maxCharacterCount: 256 * 1024);

        Assert.Equal(3, result.Length);
        Assert.Equal([2_000, 2_000, 1_000], result.Select(batch => batch.LineCount));
        Assert.Equal([2_000L, 4_000L, 5_000L], result.Select(batch => batch.EndDisplayedLineCount));
        Assert.Equal(input.Sum(batch => batch.TrimCharacterCount), result.Sum(batch => batch.TrimCharacterCount));
        Assert.Equal(string.Concat(input.Select(batch => batch.AppendedText)), string.Concat(result.Select(batch => batch.AppendedText)));
    }

    [Fact]
    public void Coalesce_UsesCharacterLimitAndKeepsOversizedSourceBatchIntact()
    {
        var input = new[]
        {
            new LogTextBatch("abc", 1, 1, 10),
            new LogTextBatch("def", 2, 1, 11),
            new LogTextBatch("oversized", 3, 1, 12),
            new LogTextBatch("x", 4, 1, 13)
        };

        var result = XtermLogTextBatchCoalescer.Coalesce(
            input,
            maxLineCount: 10,
            maxCharacterCount: 5);

        Assert.Equal(4, result.Length);
        Assert.Equal(["abc", "def", "oversized", "x"], result.Select(batch => batch.AppendedText));
        Assert.Equal([10L, 11L, 12L, 13L], result.Select(batch => batch.EndDisplayedLineCount));
    }
}

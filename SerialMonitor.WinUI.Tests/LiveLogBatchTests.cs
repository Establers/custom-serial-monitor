using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class LiveLogBatchTests
{
    private sealed class ManualClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public long Now;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void SlowFormattingLeavesTheUnreadSuffixInTheBoundedQueue()
    {
        var clock = new ManualClock();
        var queue = new MemoryBoundedQueue<int>(10, 100, _ => 10);
        for (var i = 1; i <= 6; i++) queue.Enqueue(i);
        var slice = new UiBatchSlice<int>(queue, TimeSpan.FromMilliseconds(3), 100, i => i, clock);
        var values = new List<int>();
        foreach (var item in slice.Read(6))
        {
            values.Add(item);
            clock.Now += 2;
        }
        Assert.Equal([1, 2], values);
        Assert.Equal(40, queue.RetainedBytes);
        queue.Enqueue(7);
        Assert.Equal(new[] { 3, 4, 5 }, slice.Read(3));
        Assert.Equal(new[] { 6, 7 }, slice.Read(10));
        Assert.Equal(0, queue.RetainedBytes);
    }

    [Fact]
    public void OversizedHexMakesProgressOnceAndFollowingRecordsStayInOrder()
    {
        var queue = new MemoryBoundedQueue<int>(8, 0, _ => 1);
        foreach (int value in new[] { 196608, 10000, 23000, 2 }) queue.Enqueue(value);
        var slice = new UiBatchSlice<int>(queue, TimeSpan.FromMilliseconds(3), 32768, i => i, new ManualClock());
        Assert.Equal(new[] { 196608 }, slice.Read(400));
        Assert.Equal(new[] { 10000, 23000 }, slice.Read(400));
        Assert.Equal(new[] { 2 }, slice.Read(400));
    }

    [Fact]
    public void HiddenTabWithPendingSnapshotKeepsHistoryAndPartialStateWithoutRedundantDeltas()
    {
        var hidden = new LogViewModel(100);
        var live = new LogViewModel(100);
        var deltas = new List<LogTextBatch>();
        hidden.TextBatchAppended += (_, batch) => deltas.Add(batch);
        var lines = Enumerable.Range(1, 145).Select(i => LogLine.Rx($"row {i}")).Append(
            LogLine.Rx("open ", isPartialRxSegment: true)).ToArray();
        live.AddRange(lines);
        Assert.Equal(lines.Length, hidden.AddStream(lines, omitDelta: true));
        Assert.Empty(deltas);
        Assert.Equal(live.GetXtermTextSnapshot(), hidden.GetXtermTextSnapshot());
        var last = new[] { LogLine.Rx("close") };
        live.AddRange(last);
        hidden.AddStream(last, omitDelta: false);
        Assert.Single(deltas);
        Assert.Equal(live.DisplayedLineCount, hidden.DisplayedLineCount);
        Assert.Equal(live.GetXtermTextSnapshot(), hidden.GetXtermTextSnapshot());
        Assert.Equal(live.GetVisibleSearchLinesSnapshot(), hidden.GetVisibleSearchLinesSnapshot());
    }

    [Fact]
    public void LivePrefixesAndSearchOffsetsMatchEveryTimestampFormat()
    {
        var time = new DateTimeOffset(2026, 12, 31, 23, 59, 59, 987, TimeSpan.FromHours(-4));
        foreach (var format in Enum.GetValues<TimestampDisplayFormat>())
        foreach (var direction in Enum.GetValues<LogDirection>())
        foreach (var showDirection in new[] { false, true })
        {
            var model = new LogViewModel(5);
            model.SetTimestampDisplayFormat(format);
            model.SetShowRxTxDirectionPrefixInLogView(showDirection);
            var line = new LogLine(time, direction, "한글🚀");
            model.AddRange(new[] { line });
            var prefix = showDirection || direction is LogDirection.System or LogDirection.Mark
                ? line.DirectionText + " " : "";
            var expected = $"[{line.FormatTimestamp(format)}] {prefix}{line.Text}";
            var row = Assert.Single(model.GetVisibleSearchContentSnapshot());
            Assert.Equal(expected, row.FullText);
            Assert.Equal(line.Text, row.PayloadText);
        }
    }

    [Fact]
    public void RepeatedTimestampedBurstsAvoidTemporaryStringsAndScratchArraysPerRow()
    {
        var log = new LogViewModel(10_000);
        var lines = Enumerable.Repeat(LogLine.Rx(new string('x', 32)), 160).ToArray();
        var characters = 0;
        log.TextBatchAppended += (_, batch) => characters += batch.AppendedText.Length;
        for (var i = 0; i < 10; i++) log.AddRange(lines);
        characters = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) log.AddRange(lines);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(characters > 3200 * 64);
        Assert.Equal(4800, log.CurrentVisibleLineCount);
        // Includes the retained rows and rule contexts as well as the wire text.
        Assert.InRange(bytes - 2L * characters, 0, 460L * 3200);
    }
}

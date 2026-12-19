using System.Diagnostics;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class HexEventStatisticsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryPacketEndsKeepIntervalsButDoNotJoinPatterns(bool nativeIdle)
    {
        var row = await MeasureAsync(
            Chunk(0, [0xAA, 0x55, 0xAA], nativeIdle),
            Chunk(50, [0x55], nativeIdle),
            Chunk(100, [0xAA, 0x55], nativeIdle),
            Chunk(300, [0xAA, 0x55], nativeIdle));

        Assert.Equal(3, row.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(100), row.Minimum);
        Assert.Equal(TimeSpan.FromMilliseconds(150), row.Average);
        Assert.Equal(TimeSpan.FromMilliseconds(200), row.Maximum);
    }

    [Fact]
    public async Task ActualInputLossExcludesOnlyTheGap()
    {
        var row = await MeasureAsync(
            Chunk(0, [0xAA, 0x55], offset: 0),
            Chunk(100, [0xAA, 0x55, 0xAA], offset: 2),
            Chunk(105, [0x55, 0xAA, 0x55], offset: 6),
            Chunk(305, [0xAA, 0x55], offset: 9));

        Assert.Equal(4, row.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(100), row.Minimum);
        Assert.Equal(TimeSpan.FromMilliseconds(150), row.Average);
        Assert.Equal(TimeSpan.FromMilliseconds(200), row.Maximum);
    }

    [Fact]
    public async Task EachReadContributesItsCompletionTimeOnceEvenWhenGrouped()
    {
        var row = await MeasureAsync(
            Chunk(0, [0xAA]),
            Chunk(5, [0x55, 0xAA, 0x55]),
            Chunk(8, [0xAA, 0x55]),
            Chunk(105, [0xAA, 0x55]));

        Assert.Equal(4, row.Count);
        Assert.Equal(Start.AddMilliseconds(5), row.First);
        Assert.Equal(Start.AddMilliseconds(105), row.Latest);
        Assert.Equal(TimeSpan.FromMilliseconds(3), row.Minimum);
        Assert.Equal(TimeSpan.FromMilliseconds(50), row.Average);
        Assert.Equal(TimeSpan.FromMilliseconds(97), row.Maximum);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedPatternCountsDoNotDependOn64KiBSplit(bool split)
    {
        var bytes = new byte[65_539];
        bytes[0] = bytes[^4] = bytes[^2] = 0xAA;
        bytes[1] = bytes[^3] = bytes[^1] = 0x55;
        var row = split
            ? await MeasureAsync(Chunk(0, bytes[..65_536]), Chunk(1, bytes[65_536..]))
            : await MeasureAsync(Chunk(0, bytes));

        Assert.Equal(3, row.Count);
        Assert.Equal(split ? TimeSpan.FromMilliseconds(1) : (TimeSpan?)null, row.Average);
    }

    [Fact]
    public async Task SplittingOneReadMustNotCreateAnExtraZeroInterval()
    {
        var first = new byte[65_536];
        first[0] = 0xAA;
        first[1] = 0x55;
        var row = await MeasureAsync(Chunk(0, first), Chunk(0, [0xAA, 0x55]), Chunk(100, [0xAA, 0x55]));

        Assert.Equal(3, row.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(100), row.Minimum);
        Assert.Equal(TimeSpan.FromMilliseconds(100), row.Average);
    }

    [Fact]
    public void PositiveHexIntervalBelowOneMicrosecondDoesNotDisplayAsZero()
    {
        var stats = new EventStatistics();
        var rule = new EventRule { Keyword = "AA", Mode = LogRuleMatchMode.Hex };
        stats.Record(rule, Start, stats.ResetGeneration);
        stats.Record(rule, Start.AddTicks(2), stats.ResetGeneration);
        var view = new EventStatisticsViewModel(stats);
        view.Refresh();

        var row = Assert.Single(view.Rows);
        Assert.Equal($"{0.0002} ms", row.Minimum);
        Assert.Equal(row.Minimum, row.Average);
        Assert.Equal(row.Minimum, row.Maximum);
    }

    [Fact]
    public async Task OverlappingBytesAreNeverReusedAcrossSegmentsOrInterleavedTx()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        var rule = new EventRule { Mode = LogRuleMatchMode.Hex, Keyword = "AA AA",
            MatchDirection = EventMatchDirection.Both, PopupNotificationEnabled = true };
        await detector.StartAsync(new[] { rule }, new(), token);
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        Assert.True(detector.TryEnqueue(LogLine.Rx("", [0xAA, 0xAA], 1, true, contentMode: LogRuleMatchMode.Hex)));
        Assert.True(detector.TryEnqueue(LogLine.Tx("", [0xAA, 0xAA, 0xAA, 0xAA], contentMode: LogRuleMatchMode.Hex)));
        Assert.True(detector.TryEnqueue(LogLine.Rx("", [0xAA], 2, true, contentMode: LogRuleMatchMode.Hex)));
        await detector.StopAsync(token);

        Assert.Equal(3, detector.DetectedEventCount);
        Assert.Equal(3, detector.Statistics.Total);
        Assert.True(detector.DetectedEvents.TryRead(out var rx));
        Assert.Equal(LogDirection.Rx, rx.Direction);
        Assert.True(detector.DetectedEvents.TryRead(out var tx));
        Assert.Equal(LogDirection.Tx, tx.Direction);
        Assert.False(detector.DetectedEvents.TryRead(out _));
    }

    [Fact]
    public async Task DenseMatchesCountEveryByteWithoutMultiplyingNotificationsOrCommands()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        var rule = new EventRule { Mode = LogRuleMatchMode.Hex, Keyword = "00",
            PopupNotificationEnabled = true, TriggerSequenceName = "Recover" };
        await detector.StartAsync(new[] { rule }, new(), token);
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        Assert.True(detector.TryEnqueue(LogLine.Rx("", new byte[65_536], contentMode: LogRuleMatchMode.Hex)));
        await detector.StopAsync(token);

        var row = Assert.Single(detector.Statistics.Read(-1)!.Rows);
        Assert.Equal(65_536, row.Count);
        Assert.Equal(65_536, detector.DetectedEventCount);
        Assert.Null(row.Average);
        Assert.True(detector.DetectedEvents.TryRead(out var notice));
        Assert.True(notice.PopupNotificationEnabled);
        Assert.False(detector.DetectedEvents.TryRead(out _));
        Assert.True(detector.SequenceTriggerEvents.TryRead(out _));
        Assert.Equal(0, detector.CoalescedSequenceTriggerCount);
        Assert.Equal(0, detector.DroppedOutputEventCount);
    }

    private static ReceivedByteChunk Chunk(int ms, byte[] bytes, bool nativeIdle = false, long? offset = null) =>
        new(bytes, Stopwatch.Frequency + ms * Stopwatch.Frequency / 1000, nativeIdle, offset, Start.AddMilliseconds(ms));

    private static async Task<EventStatistics.Row> MeasureAsync(params ReceivedByteChunk[] chunks)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Channel.CreateBounded<ReceivedByteChunk>(chunks.Length);
        foreach (var chunk in chunks) Assert.True(source.Writer.TryWrite(chunk));
        source.Writer.Complete();
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 20);
        await pipeline.StartAsync(source.Reader, new(), token);
        await pipeline.DrainAsync(token);

        await using var detector = new EventDetector { CaptureEventDetails = false };
        var rule = new EventRule { Keyword = "AA 55", Mode = LogRuleMatchMode.Hex };
        await detector.StartAsync(new[] { rule }, new(), token);
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        while (pipeline.Logs.TryRead(out var line)) Assert.True(detector.TryEnqueue(line));
        await detector.StopAsync(token);
        Assert.Equal(0, detector.ErrorCount);
        Assert.Equal(0, detector.RuleEvaluationErrorCount);
        var snapshot = detector.Statistics.Read(-1)!;
        var row = Assert.Single(snapshot.Rows);
        Assert.Equal(row.Count, snapshot.Total);
        Assert.Equal(row.Count, detector.DetectedEventCount);
        return row;
    }
}

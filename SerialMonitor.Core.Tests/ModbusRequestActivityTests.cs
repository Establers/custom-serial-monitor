using SerialMonitor.Core.Protocols;
using static SerialMonitor.Core.Protocols.ModbusRtuRequestBuilder;

namespace SerialMonitor.Core.Tests;

public sealed class ModbusRequestActivityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static ModbusRtuFrame Request(int id, byte[] data, int age = 1000) =>
        new(id, 1, Now.AddMilliseconds(-age), ProtocolDirection.Rx, data, ModbusFrameKind.Request, ModbusCrcStatus.Valid);

    [Fact]
    public void KeyIncludesQuantityAndBothReadWriteRangesButNotWrittenValues()
    {
        IProtocolFrame[] frames =
        [
            Request(1, Read(1, 3, 0, 1)), Request(2, Read(1, 3, 0, 2)), Request(3, Read(1, 4, 0, 2)),
            Request(4, Read(2, 3, 0, 1)), Request(5, Read(1, 3, 1, 1)),
            Request(6, ReadWriteMultiple(1, 0, 1, 7, [3])), Request(7, ReadWriteMultiple(1, 0, 1, 8, [4])),
            Request(8, ReadWriteMultiple(1, 0, 1, 8, [1, 2])), Request(9, ReadWriteMultiple(1, 0, 1, 8, [5])),
            Request(10, WriteMultiple(1, 16, 12, [3, 4])), Request(11, WriteMultiple(1, 16, 12, [5, 6]))
        ];
        var rows = ModbusRequestActivity.Summarize(frames, Now);
        Assert.Equal(9, rows.Length);
        Assert.Equal(2, rows.Single(r => r.Key == new ModbusRequestKey(1, 16, 12, 2)).Count);
        Assert.Equal(new long[] { 7, 9 }, ModbusRequestActivity.SelectPackets(frames, Now, new(1, 23, 0, 1, 8, 1)).Select(f => f.Id));
        Assert.Equal(2, rows[^1].Key.Unit);
    }

    [Fact]
    public void OnlyTheLatestContiguousSegmentWithinOneMinuteContributes()
    {
        var first = Request(1, Read(2, 3, 0, 1));
        IProtocolFrame[] frames =
        [
            first with { Session = 0 }, first with { Id = 2, CaptureSegment = -1 },
            first with { Id = 3, Timestamp = Now.AddMinutes(-1) },
            first with { Id = 4, Kind = ModbusFrameKind.RequestOrResponse },
            first with { Id = 5, CrcStatus = ModbusCrcStatus.Invalid },
            first with { Id = 6, Timestamp = Now.AddSeconds(1) },
            Request(7, WriteMultiple(0, 16, 0, [3])), Request(8, [1, 3, 255, 255, 0, 2, 0, 0]),
            first with { Id = 9 },
            first with { Id = 10, Kind = ModbusFrameKind.Response, ResponseMatch = new(3, TimeSpan.FromMilliseconds(2), false) }
        ];
        var activity = Assert.Single(ModbusRequestActivity.Summarize(frames, Now));
        Assert.Equal(1, activity.Count);
        Assert.Null(activity.LastReply);
        Assert.Equal(9, Assert.Single(ModbusRequestActivity.SelectPackets(frames, Now, activity.Key)).Id);
        Assert.Empty(ModbusRequestActivity.Summarize(frames, Now.AddMinutes(2)));
    }

    [Fact]
    public void OnlyConfirmedNormalTimedResponsesContributeToAverage()
    {
        var r = Request(1, Read(7, 3, 0, 2), 3000);
        ModbusRtuFrame Reply(int id, int? delay, bool shared = false, bool error = false) =>
            r with
            {
                Id = id, Timestamp = r.Timestamp.AddSeconds(id / 2 - 1).AddMilliseconds(delay ?? 0),
                Kind = error ? ModbusFrameKind.Exception : ModbusFrameKind.Response,
                Bytes = error ? new byte[] { 7, 0x83, 6, 0, 0 } : new byte[] { 7, 3, 4, 0, 0, 0, 0, 0, 0 },
                ResponseMatch = new(id - 1, delay.HasValue ? TimeSpan.FromMilliseconds(delay.Value) : null, shared)
            };
        IProtocolFrame[] frames = [r, Reply(2, 12), r with { Id = 3, Timestamp = Now.AddSeconds(-2) },
            Reply(4, null, true), r with { Id = 5, Timestamp = Now.AddSeconds(-1) }, Reply(6, 15, error: true)];
        var row = Assert.Single(ModbusRequestActivity.Summarize(frames, Now));
        Assert.Equal(1000d, row.PeriodMs);
        Assert.Equal(3, row.Count);
        Assert.Equal(1, row.Exceptions);
        Assert.Equal(12d, row.AverageMs);
        Assert.Equal(1, row.TimedReplies);
        Assert.Equal(frames[^1].Timestamp, row.LastReply);
        Assert.Equal(6, ModbusRequestActivity.SelectPackets(frames, Now, row.Key).Count());
    }

    [Theory]
    [InlineData(1000, 500, true)]
    [InlineData(3000, 3000, false)]
    public void IrregularOrSameBatchObservationsDoNotInventAPeriod(int middle, int last, bool measurable)
    {
        var bytes = Read(1, 4, 7, 2);
        var row = Assert.Single(ModbusRequestActivity.Summarize(
            [Request(1, bytes, 3000), Request(2, bytes, middle), Request(3, bytes, last)], Now));
        Assert.Equal(measurable, row.HasInterval);
        Assert.Null(row.PeriodMs);
    }

    [Fact]
    public void IdenticalSingleWriteLayoutsOnlyCountCertainTxAndDoNotClaimAReply()
    {
        var write = Request(1, [1, 6, 0, 8, 0, 9, 0, 0]);
        var row = Assert.Single(ModbusRequestActivity.Summarize(
            [write, write with { Id = 2, Direction = ProtocolDirection.Tx },
                write with { Id = 3, Kind = ModbusFrameKind.RequestOrResponse }], Now));
        Assert.Equal(1, row.Count);
        Assert.False(row.Key.HasDistinctReply);
        Assert.Null(row.LastReply);
    }

    [Fact]
    public void FullBufferDoesNotAssociateAnOrphanReplyWithANewerRequest()
    {
        var frame = Request(1, Read(1, 3, 0, 1));
        var retained = Enumerable.Range(2, ModbusRtuAnalyzer.DefaultHistoryCapacity)
            .Select(id => frame with { Id = id }).ToArray();
        retained[0] = frame with { Id = 2, Kind = ModbusFrameKind.Response, ResponseMatch = new(1, null, true) };
        var row = Assert.Single(ModbusRequestActivity.Summarize(retained, Now));
        Assert.Equal(retained.Length - 1, row.Count);
        Assert.Null(row.LastReply);
        Assert.Null(row.AverageMs);
        Assert.Null(row.PeriodMs);
    }

    [Fact]
    public async Task MatchedThreeByteCoilPayloadIsIncludedEvenWhenTheFrameIsRequestLength()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        // FC01 returns three data bytes for 24 coils. An eight-byte response
        // resembles a request, but its last two data bytes cannot be a quantity.
        byte[] reply = [1, 1, 3, 0x55, 0xff, 0xff, 0, 0];
        var crc = ModbusRtuCrc.Compute(reply.AsSpan(0, 6));
        reply[6] = (byte)crc;
        reply[7] = (byte)(crc >> 8);
        Assert.True(analyzer.TryEnqueue(Read(1, 1, 0, 24), ProtocolDirection.Tx, 1, Now.AddMilliseconds(-15)));
        Assert.True(analyzer.TryEnqueue(reply, ProtocolDirection.Rx, 1, Now));
        var snapshot = await ModbusRtuAnalyzerTests.Wait(analyzer, s => s.TotalFrames == 2);
        Assert.Equal(1L, snapshot.Frames![1].ResponseMatch?.RequestId);
        var row = Assert.Single(ModbusRequestActivity.Summarize(snapshot.Results!, Now));
        Assert.Equal(15d, row.AverageMs);
        Assert.Equal(Now, row.LastReply);
        Assert.Equal(new long[] { 1, 2 }, ModbusRequestActivity.SelectPackets(snapshot.Results!, Now, row.Key).Select(f => f.Id));
    }

    [Fact]
    public void ReusedWindowKeepsSparseMatchesUniqueAndIsolatesEarlierSnapshots()
    {
        var window = new ModbusRequestWindow();
        var first = Request(71, Read(1, 3, 0, 2), 2500);
        var second = Request(98, Read(1, 3, 16, 2), 1000);
        var response = second with
        {
            Id = 101, Timestamp = Now, Kind = ModbusFrameKind.Exception,
            Bytes = Convert.FromHexString("018302C0F1"), ResponseMatch = new(98, null, true)
        };
        var original = window.Refresh([first, second], Now)[1];
        IProtocolFrame[] withReply = [first, second, response, response with { Id = 120 }];
        var rows = window.Refresh(withReply, Now);
        Assert.Equal(0, original.Exceptions);
        Assert.Equal(0, rows[0].Exceptions);
        Assert.Equal(1, rows[1].Exceptions);
        Assert.Equal(new long[] { 98, 101 }, ModbusRequestActivity.SelectPackets(withReply, Now, original.Key).Select(f => f.Id));
        Assert.Equal(0, Assert.Single(window.Refresh([first, response], Now)).Exceptions);
        Assert.Empty(window.Refresh([], Now));
    }

    [Fact]
    public async Task EchoAfterARetryDoesNotAddAnotherRequestOrResolveOverlappingReplies()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var read = Read(1, 3, 0, 2);
        foreach (var age in new[] { 1000, 500 })
        {
            Assert.True(analyzer.TryEnqueue(read, ProtocolDirection.Tx, 1, Now.AddMilliseconds(-age)));
            Assert.True(analyzer.TryEnqueue(read, ProtocolDirection.Rx, 1, Now.AddMilliseconds(1 - age)));
        }
        Assert.True(analyzer.TryEnqueue(Convert.FromHexString("018302C0F1"), ProtocolDirection.Rx, 1, Now));
        var snapshot = await ModbusRtuAnalyzerTests.Wait(analyzer, s => s.TotalFrames == 5);
        var row = Assert.Single(ModbusRequestActivity.Summarize(snapshot.Results!, Now));
        Assert.Equal(2, row.Count);
        Assert.Null(row.LastReply);
        Assert.Null(snapshot.Frames![4].ResponseMatch);
        Assert.Equal(new long[] { 1, 3 }, ModbusRequestActivity.SelectPackets(snapshot.Results!, Now, row.Key).Select(f => f.Id));
    }

    [Fact]
    public async Task EchoIsKeptInRawListButNotCountedAsASecondRead()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var read = Read(1, 3, 0, 2);
        Assert.True(analyzer.TryEnqueue(read, ProtocolDirection.Tx, 1, Now.AddMilliseconds(-15)));
        Assert.True(analyzer.TryEnqueue(read, ProtocolDirection.Rx, 1, Now.AddMilliseconds(-13)));
        Assert.True(analyzer.TryEnqueue(Convert.FromHexString("018302C0F1"), ProtocolDirection.Rx, 1, Now));
        var snapshot = await ModbusRtuAnalyzerTests.Wait(analyzer, s => s.TotalFrames == 3);
        var row = Assert.Single(ModbusRequestActivity.Summarize(snapshot.Results!, Now));
        Assert.Equal(1, row.Count);
        Assert.Equal(1, row.Exceptions);
        Assert.Equal(new long[] { 1, 3 }, ModbusRequestActivity.SelectPackets(snapshot.Results!, Now, row.Key).Select(f => f.Id));
    }
}

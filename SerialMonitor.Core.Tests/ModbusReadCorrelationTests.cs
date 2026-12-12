using System.Buffers.Binary;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Tests;

public sealed class ModbusReadCorrelationTests
{
    [Theory]
    [InlineData(1, ProtocolDirection.Rx, 1)]
    [InlineData(2, ProtocolDirection.Rx, 2)]
    [InlineData(3, ProtocolDirection.Tx, 3)]
    [InlineData(4, ProtocolDirection.Rx, 4)]
    [InlineData(23, ProtocolDirection.Rx, 3)]
    public async Task ReadRangeSurvivesEvenAfterRequestEviction(byte function, ProtocolDirection direction, byte area)
    {
        await using var analyzer = new ModbusRtuAnalyzer(historyCapacity: 1);
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.UtcNow;
        var request = function == 23 ? ModbusRtuRequestBuilder.ReadWriteMultiple(17, 39, 2, 100, [25])
            : ModbusRtuRequestBuilder.Read(17, function, 39, 2);
        var response = Packet(function <= 2 ? [17, function, 1, 2] : [17, function, 4, 0, 11, 0, 12]);
        Assert.True(analyzer.TryEnqueue(request, direction, 1, time));
        Assert.True(analyzer.TryEnqueue(response, ProtocolDirection.Rx, 1, time.AddMilliseconds(5)));
        var state = await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == 2);
        var frame = Assert.IsType<ModbusRtuFrame>(Assert.Single(state.Results!));
        Assert.Equal(new ModbusReadMatch(1, area, 39, 2), frame.ReadMatch);
        Assert.Equal(new ModbusResponseMatch(1, TimeSpan.FromMilliseconds(5), false), frame.ResponseMatch);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 7)]
    public async Task TimingUsesTheActualInputsAtBothSidesOfTheBoundary(bool shared, int milliseconds)
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.UtcNow;
        var request = ModbusRtuRequestBuilder.Read(1, 3, 25, 1);
        var response = Packet([1, 3, 2, 0, 10]);
        void Receive(byte[] bytes, int offset) =>
            Assert.True(analyzer.TryEnqueue(bytes, ProtocolDirection.Rx, 1, time.AddMilliseconds(offset)));
        Receive(request[..4], -3);
        if (shared) Receive([..request[4..], ..response[..3]], 0);
        else
        {
            Receive(request[4..], 0);
            Receive(response[..3], milliseconds);
        }
        Receive(response[3..], milliseconds + 3);
        var result = await ModbusRtuAnalyzerTests.Wait(analyzer, s => s.TotalFrames == 2);
        var match = result.Frames![1].ResponseMatch;
        Assert.Equal(new ModbusResponseMatch(1, milliseconds == 0 ? null : TimeSpan.FromMilliseconds(milliseconds), shared), match);
    }

    [Theory]
    [InlineData(15, 39, true)]
    [InlineData(16, 39, true)]
    [InlineData(16, 40, false)]
    public async Task MultipleWriteRequiresMatchingAddressAndCount(byte function, byte address, bool matches)
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var request = ModbusRtuRequestBuilder.WriteMultiple(1, function, 39, [0, 1]);
        var response = Packet([1, function, 0, address, 0, 2]);
        Assert.True(analyzer.TryEnqueue(request.Concat(response).ToArray(), ProtocolDirection.Rx, 1, DateTimeOffset.UtcNow));
        var result = await ModbusRtuAnalyzerTests.Wait(analyzer, s => s.TotalFrames == 2);
        Assert.Equal(matches, result.Frames![1].ResponseMatch is { RequestId: 1, SharedReceive: true });
        Assert.Null(result.Frames[1].ReadMatch);
    }

    [Theory]
    [InlineData("unit")]
    [InlineData("function")]
    [InlineData("count")]
    [InlineData("crc")]
    [InlineData("expired")]
    [InlineData("overlapping")]
    [InlineData("session")]
    [InlineData("clear")]
    [InlineData("dropped")]
    [InlineData("exception")]
    public async Task UncertainReadsNeverCarryAnAddress(string reason)
    {
        await using var analyzer = new ModbusRtuAnalyzer(queueByteLimit: 32);
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.UtcNow;
        analyzer.TryEnqueue(ModbusRtuRequestBuilder.Read(1, 3, 25, 2), ProtocolDirection.Rx, 1, time);
        await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == 1);
        var expected = 2;
        if (reason == "overlapping")
        {
            analyzer.TryEnqueue(ModbusRtuRequestBuilder.Read(1, 3, 39, 2), ProtocolDirection.Rx, 1, time.AddMilliseconds(4));
            expected++;
        }
        if (reason == "exception")
        {
            analyzer.TryEnqueue(Packet([1, 0x83, 2]), ProtocolDirection.Rx, 1, time.AddMilliseconds(4));
            expected++;
        }
        if (reason == "clear") analyzer.Clear();
        if (reason == "dropped") Assert.False(analyzer.TryEnqueue(new byte[33], ProtocolDirection.Rx, 1, time));

        var response = reason == "count" ? Packet([1, 3, 2, 0, 10]) :
            Packet([(byte)(reason == "unit" ? 2 : 1), (byte)(reason == "function" ? 4 : 3), 4, 0, 10, 0, 20]);
        if (reason == "crc") response[^1] ^= 1;
        analyzer.TryEnqueue(response, ProtocolDirection.Rx, reason == "session" ? 2 : 1,
            time.AddMilliseconds(reason == "expired" ? 2100 : 8));
        var state = await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == expected);
        Assert.Null(state.Frames![^1].ReadMatch);
        Assert.Null(state.Frames[^1].ResponseMatch);
        if (reason == "exception")
        {
            Assert.Equal(new ModbusResponseMatch(1, TimeSpan.FromMilliseconds(4), false), state.Frames[1].ResponseMatch);
            Assert.Null(state.Frames[1].ReadMatch);
        }
    }

    [Fact]
    public async Task DroppedInputSeparatesHistoryEvenWhenTheNextReadIsValid()
    {
        await using var analyzer = new ModbusRtuAnalyzer(queueByteLimit: 32);
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.UtcNow;
        for (var i = 1; i <= 2; i++)
        {
            Assert.True(analyzer.TryEnqueue(ModbusRtuRequestBuilder.Read(1, 3, 9, 1), ProtocolDirection.Tx, 1, time));
            Assert.True(analyzer.TryEnqueue(Packet([1, 3, 2, 0, (byte)i]), ProtocolDirection.Rx, 1, time.AddMilliseconds(5)));
            await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == i * 2);
            if (i == 1) Assert.False(analyzer.TryEnqueue(new byte[33], ProtocolDirection.Rx, 1, time.AddMilliseconds(10)));
            time = time.AddMilliseconds(20);
        }
        var frames = analyzer.Snapshot().Results!.Cast<ModbusRtuFrame>().ToArray();
        Assert.NotNull(frames[1].ReadMatch);
        Assert.NotNull(frames[3].ReadMatch);
        Assert.Equal(frames[0].CaptureSegment, frames[1].CaptureSegment);
        Assert.NotEqual(frames[1].CaptureSegment, frames[3].CaptureSegment);
    }

    [Fact]
    public async Task TxEchoIsIgnoredAndEachRequestMatchesOnlyOneResponse()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var request = ModbusRtuRequestBuilder.Read(1, 3, 39, 1);
        var response = Packet([1, 3, 2, 0, 10]);
        var time = DateTimeOffset.UtcNow;
        analyzer.TryEnqueue(request, ProtocolDirection.Tx, 1, time);
        analyzer.TryEnqueue(request, ProtocolDirection.Rx, 1, time.AddMilliseconds(1));
        analyzer.TryEnqueue(response, ProtocolDirection.Rx, 1, time.AddMilliseconds(5));
        analyzer.TryEnqueue(response, ProtocolDirection.Rx, 1, time.AddMilliseconds(9));
        var state = await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == 4);
        var frames = state.Results!.Cast<ModbusRtuFrame>().ToArray();
        Assert.Equal(new ModbusReadMatch(1, 3, 39, 1), frames[2].ReadMatch);
        Assert.Equal(new ModbusResponseMatch(1, TimeSpan.FromMilliseconds(5), false), frames[2].ResponseMatch);
        Assert.Null(frames[3].ResponseMatch);
        Assert.Null(frames[3].ReadMatch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedReplyFromOverlappingReadsCannotAcquireTheNextRequestsAddress(bool firstReplyIsException)
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.UtcNow;
        var response = Packet([1, 3, 2, 0, 10]);
        byte[][] packets =
        [
            ModbusRtuRequestBuilder.Read(1, 3, 25, 1),
            ModbusRtuRequestBuilder.Read(1, 3, 39, 1),
            firstReplyIsException ? Packet([1, 0x83, 2]) : response,
            ModbusRtuRequestBuilder.Read(1, 3, 53, 1),
            response,
            response,
            ModbusRtuRequestBuilder.Read(1, 3, 67, 1),
            response
        ];
        for (var i = 0; i < packets.Length; i++)
            Assert.True(analyzer.TryEnqueue(packets[i], ProtocolDirection.Rx, 1, time.AddMilliseconds(i)));

        var state = await ModbusRtuAnalyzerTests.Wait(analyzer, value => value.TotalFrames == packets.Length);
        var frames = state.Results!.Cast<ModbusRtuFrame>().ToArray();
        Assert.Null(frames[4].ReadMatch);
        Assert.Null(frames[5].ReadMatch);
        Assert.Equal(new ModbusReadMatch(7, 3, 67, 1), frames[7].ReadMatch);
    }

    private static byte[] Packet(byte[] bytes)
    {
        Array.Resize(ref bytes, bytes.Length + 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(^2), ModbusRtuCrc.Compute(bytes.AsSpan(..^2)));
        return bytes;
    }
}

using System.Diagnostics;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalReceiveBoundaryTests
{
    private static readonly DateTimeOffset BeforeMidnight = new(2025, 6, 1, 23, 59, 59, 990, TimeSpan.Zero);
    private static ReceivedByteChunk Chunk(byte[] bytes, DateTimeOffset time, long? offset = null) =>
        new(bytes, Stopwatch.GetTimestamp(), streamOffset: offset, receivedAt: time);

    [Fact]
    public async Task DelayedLinesUseCompletingChunkTimeIncludingTheFinalPartial()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = Channel.CreateUnbounded<ReceivedByteChunk>();
        var afterMidnight = BeforeMidnight.AddMilliseconds(20);
        source.Writer.TryWrite(Chunk("first\r\nsec"u8.ToArray(), BeforeMidnight));
        source.Writer.TryWrite(Chunk("ond\r\ntail"u8.ToArray(), afterMidnight));
        source.Writer.TryWrite(Chunk([], afterMidnight.AddSeconds(1)));
        source.Writer.Complete();
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        await pipeline.StartAsync(source.Reader, new() { RxLineEnding = RxLineEndingMode.Crlf }, deadline.Token);
        await pipeline.DrainAsync(deadline.Token);
        var lines = new List<LogLine>();
        await foreach (var line in pipeline.Logs.ReadAllAsync(deadline.Token)) lines.Add(line);

        Assert.Equal(new[] { "first", "second", "tail" }, lines.Select(l => l.Text));
        Assert.Equal(new[] { BeforeMidnight, afterMidnight, afterMidnight }, lines.Select(l => l.Timestamp));
        Assert.True(lines[^1].IsPartialRxSegment);
    }

    [Theory]
    [InlineData("0D", "0D")]
    [InlineData("410D", "410D")]
    [InlineData("410D0A", "41")]
    public async Task CrlfAtEndOfStreamPreservesOnlyUnpairedCr(string input, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = Channel.CreateUnbounded<ReceivedByteChunk>();
        source.Writer.TryWrite(Chunk(Convert.FromHexString(input), BeforeMidnight));
        source.Writer.Complete();
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        await pipeline.StartAsync(source.Reader, new() { RxLineEnding = RxLineEndingMode.Crlf }, deadline.Token);
        await pipeline.DrainAsync(deadline.Token);

        var line = await pipeline.Logs.ReadAsync(deadline.Token);
        Assert.Equal(expected, Convert.ToHexString(line.RawBytes!));
        Assert.Equal(BeforeMidnight, line.Timestamp);
        Assert.False(pipeline.Logs.TryRead(out _));
    }

    [Theory]
    [InlineData("newline")]
    [InlineData("stop")]
    [InlineData("gap")]
    [InlineData("mode switch")]
    public async Task IdleFlushKeepsCrUntilItsMeaningIsKnown(string boundary)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var source = Channel.CreateUnbounded<ReceivedByteChunk>();
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        await pipeline.StartAsync(source.Reader, new() { RxLineEnding = RxLineEndingMode.Crlf }, deadline.Token);
        try
        {
            source.Writer.TryWrite(Chunk("A\r"u8.ToArray(), BeforeMidnight, 0));
            var partial = await pipeline.Logs.ReadAsync(deadline.Token);
            Assert.Equal("A", partial.Text);
            Assert.Equal(BeforeMidnight, partial.Timestamp);
            var later = BeforeMidnight.AddSeconds(1);

            switch (boundary)
            {
                case "newline":
                    source.Writer.TryWrite(Chunk("\n"u8.ToArray(), later, 2));
                    var newline = await pipeline.Logs.ReadAsync(deadline.Token);
                    Assert.True(newline.IsPartialRxTerminator);
                    Assert.Equal(later, newline.Timestamp);
                    return;
                case "stop": await pipeline.StopAsync(deadline.Token); break;
                case "gap": source.Writer.TryWrite(Chunk("B\r\n"u8.ToArray(), later, 3)); break;
                case "mode switch": pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 10); break;
            }
            var cr = await pipeline.Logs.ReadAsync(deadline.Token);
            Assert.Equal("\r", cr.Text);
            Assert.Equal(new byte[] { 13 }, cr.RawBytes);
            Assert.Equal(BeforeMidnight, cr.Timestamp);
        }
        finally
        {
            source.Writer.TryComplete();
            await pipeline.DrainAsync(deadline.Token);
        }
    }
}

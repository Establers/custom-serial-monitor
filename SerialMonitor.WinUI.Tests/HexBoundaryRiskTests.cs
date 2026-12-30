using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using SerialMonitor.Tools;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class HexBoundaryRiskTests
{
    [Theory]
    [InlineData(0, 0, 14, 27, 27, HexBoundaryRisk.None)]
    [InlineData(0, 0, 15, 27, 27, HexBoundaryRisk.PossibleSplit)]
    [InlineData(0, 0, 60, 0, 27, HexBoundaryRisk.None)]
    [InlineData(0, 0, 60, 27, 0, HexBoundaryRisk.None)]
    [InlineData(1, 27, 60, 27, 27, HexBoundaryRisk.None)]
    [InlineData(1, 27, 60, 67, 67, HexBoundaryRisk.PossibleMerge)]
    [InlineData(1, 27, 60, 27, 67, HexBoundaryRisk.PossibleMerge)]
    [InlineData(1, 27, 3, 67, 67, HexBoundaryRisk.None)]
    [InlineData(16, 27, 60, 27, 27, HexBoundaryRisk.PossibleSplit)]
    public void OnlyUnobservedIntervalsAreFlagged(int observed, int tail, int gap, int queued, int count,
        HexBoundaryRisk expected)
    {
        var progress = new NativeReadProgress();
        var start = Stopwatch.Frequency;
        long At(int ms) => start + (long)Math.Ceiling(ms * Stopwatch.Frequency / 1000d);
        progress.ObserveFullRead(start, At(observed), (uint)tail);
        var previous = progress.TakeFullRead(queued > 0);
        Assert.Equal(expected, previous.Classify(At(gap), (uint)queued, count, 15));
        Assert.Equal(default, progress.TakeFullRead(true));
        progress.ObserveFullRead(start, At(observed), (uint)tail);
        progress.Abandon();
        Assert.Equal(default, progress.TakeFullRead(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataPreservesBytesAndTimingAndEndsWithTheAffectedGroup(bool buffered)
    {
        var token = TestContext.Current.CancellationToken;
        var channel = Channel.CreateBounded<ReceivedByteChunk>(3);
        long start = Stopwatch.GetTimestamp(), ms = Stopwatch.Frequency / 1000;
        var progress = new NativeReadProgress();
        var risk = buffered ? HexBoundaryRisk.PossibleMerge : HexBoundaryRisk.PossibleSplit;
        var last = ReceivedByteChunk.Rent([2, 3], start + 80 * ms, true, 1, progress: progress,
            firstObserved: start + 60 * ms, bufferedAt: buffered ? start + ms : 0, boundaryRisk: risk);
        using var capture = last.Snapshot(backlogSince: 123);
        Assert.Equal(risk, capture.BoundaryRisk);
        Assert.Equal(start + 60 * ms, capture.FirstObserved);
        Assert.Equal(123, capture.BacklogSince);
        Assert.True(capture.EndsAtNativeIdleBoundary);
        Assert.True(channel.Writer.TryWrite(ReceivedByteChunk.Rent([1], start, false, 0, progress: progress)));
        Assert.True(channel.Writer.TryWrite(last));
        Assert.True(channel.Writer.TryWrite(ReceivedByteChunk.Rent([4], start + 120 * ms, true, 3)));
        channel.Writer.Complete();
        var pipe = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipe.ConfigureRxDisplay(RxDisplayMode.Hex, 15);
        await pipe.StartAsync(channel.Reader, new() { Encoding = RxEncodingMode.Hex }, token);
        await pipe.DrainAsync(token);
        var data = new List<LogLine>();
        await foreach (var line in pipe.Logs.ReadAllAsync(token))
            if (line.RawBytes is not null) data.Add(line);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data.SelectMany(line => line.RawBytes!));
        Assert.Equal(buffered ? 2 : 3, pipe.HexGroupFlushCount);
        Assert.Equal(risk, data[^2].BoundaryRisk);
        Assert.Equal(HexBoundaryRisk.None, data[^1].BoundaryRisk);
        Assert.Equal(new byte[] { 2, 3 }, capture.Bytes);
    }

    [Fact]
    public void StatusIncludesBothCountersAndOnlyTheLatestAffectedRange()
    {
        var timing = new SerialRxTiming();
        Assert.Empty(timing.HexBoundarySummary());
        timing.NoteHexRisk(HexBoundaryRisk.PossibleSplit, 288, 27);
        timing.NoteHexRisk(HexBoundaryRisk.PossibleMerge, 603, 67);
        var text = timing.HexBoundarySummary();
        Assert.Contains("splits 1, possible merges 1", text);
        Assert.Contains("PossibleMerge at RX offset 603, 67 B", text);
        Assert.Empty(new SerialRxTiming().HexBoundarySummary());
    }

    [SerialSessionBoundaryTests.Pair1Fact]
    public async Task DelayedNativeReaderReportsBothBlindIntervalsOnTheRealChannel()
    {
        SerialSessionBoundaryTests.VerifyPair();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        const int baud = 460800;
        int full = Win32SerialTransport.ReadLimit(15, baud, 65536);
        using var port = new Win32SerialTransport(new() { PortName = "COM4", BaudRate = baud },
            new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 15 });
        port.Open();
        using var sender = new Win32Peer("COM5", baud);
        sender.Open();
        var handle = (SafeFileHandle)typeof(Win32SerialTransport)
            .GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(port)!;
        async Task WaitForBytes(int count)
        {
            while (Win32SerialIo.Status(handle, out _).InQueue < count)
                await Task.Delay(1, token);
        }

        foreach (var merge in new[] { false, true })
        {
            var bytes = Enumerable.Range(0, full + (merge ? 67 : 27)).Select(i => (byte)i).ToArray();
            int firstWrite = merge ? full + 27 : full;
            sender.Write(bytes.AsSpan(0, firstWrite), token);
            await WaitForBytes(firstWrite);
            var head = port.ReadNativeCompletion(token);
            Assert.Equal(bytes[..full], head.Bytes.ToArray());
            Assert.False(head.EndsAtNativeIdleBoundary);
            Assert.Equal(merge ? 27u : 0u, Win32SerialIo.Status(handle, out _).InQueue);
            // Delay the actual native read, even when observer delivery
            // happens independently of the port reader.
            if (merge) await Task.Delay(40, token);
            sender.Write(bytes.AsSpan(firstWrite), token);
            await WaitForBytes(bytes.Length - full);
            await Task.Delay(60, token);
            var tail = port.ReadNativeCompletion(token);
            Assert.Equal(bytes[full..], tail.Bytes.ToArray());
            var expected = merge ? HexBoundaryRisk.PossibleMerge : HexBoundaryRisk.PossibleSplit;
            Assert.Equal(expected, tail.BoundaryRisk);
            Assert.True(tail.EndsAtNativeIdleBoundary);
        }
    }
}

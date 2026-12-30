using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class BridgeOrderedLifecycleTests
{
    [Theory]
    [InlineData(RxDisplayMode.Terminal)]
    [InlineData(RxDisplayMode.Hex)]
    public async Task RefusingOneLinePreservesTheRestOfTheReadAndTheQueue(RxDisplayMode mode)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Channel.CreateBounded<ReceivedByteChunk>(8);
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(3)) { OrderInput = source.Writer.TryWrite };
        var kept = new List<LogLine>();
        int attempts = 0;
        bridge.OrderedOutput = line =>
        {
            if (++attempts == 2) return false;
            kept.Add(line);
            return true;
        };
        byte[] Record(byte value) => mode == RxDisplayMode.Hex
            ? Enumerable.Repeat(value, BridgeLogProcessor.MaxHexLogBytes).ToArray()
            : [value, 10];

        var now = DateTimeOffset.Now;
        Assert.True(bridge.TryObserve([.. Record(65), .. Record(66), .. Record(67)], mode, RxEncodingMode.Utf8, now));
        Assert.True(bridge.TryObserve(Record(68), mode, RxEncodingMode.Utf8, now));
        while (source.Reader.TryRead(out var marker))
        {
            using (marker) await bridge.AdmitAsync(marker.External!, token);
        }
        Assert.Equal(3, await bridge.FlushAsync(token));
        Assert.Equal(1, bridge.DroppedOutputLineCount);
        Assert.Equal(0, bridge.PendingInputChunkCount);
        Assert.Equal(0, bridge.DroppedInputChunkCount);
        Assert.Equal(new byte[] { 65, 67, 68 }, kept.Select(line => line.RawBytes![0]));
        Assert.NotEqual(kept[0].RxStreamId, kept[1].RxStreamId);
        Assert.Equal(kept[1].RxStreamId, kept[2].RxStreamId);
        Assert.All(kept, line => Assert.True(line.IsExternalInput));
    }

    [Fact]
    public async Task LostDecoderPrefixCannotCompleteACharacterAfterTheGap()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(3));
        LogLine? kept = null;
        bridge.OrderedOutput = _ => false;
        Assert.True(bridge.TryEnqueue([0xEA], RxDisplayMode.Terminal, RxEncodingMode.Utf8));
        await bridge.FlushAsync(interleaved: true, token);
        bridge.OrderedOutput = line => { kept = line; return true; };
        Assert.True(bridge.TryEnqueue([0xB0, 0x80, 10], RxDisplayMode.Terminal, RxEncodingMode.Utf8));
        await bridge.FlushAsync(token);
        Assert.Equal(1, bridge.DroppedOutputLineCount);
        Assert.NotNull(kept);
        Assert.DoesNotContain("가", kept.Text);
        Assert.True(bridge.DecodeErrorCount > 0);
    }

    [Fact]
    public async Task AbortingABlockedParserRetiresItsMarkersBeforeRestart()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var source = Channel.CreateBounded<ReceivedByteChunk>(8);
        await using var bridge = new BridgeLogProcessor { OrderInput = source.Writer.TryWrite };
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.AttachBridgeLogs(bridge);
        await pipeline.StartAsync(source.Reader, new(), token);
        try
        {
            var burst = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("A\n", 10_005)));
            await source.Writer.WriteAsync(ReceivedByteChunk.Capture(burst), token);
            while (pipeline.Logs.Count < 10_000) await Task.Delay(5, token);
            Assert.True(bridge.TryEnqueue("ab\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            Assert.True(bridge.TryEnqueue("c\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            var flush = bridge.FlushAsync(token);
            await pipeline.StopAsync(token);
            await flush;
            Assert.Equal(0, bridge.PendingInputChunkCount);
            Assert.Equal(2, bridge.DroppedInputChunkCount);
            Assert.Equal(5, bridge.DroppedInputByteCount);

            var fresh = Channel.CreateBounded<ReceivedByteChunk>(8);
            bridge.OrderInput = fresh.Writer.TryWrite;
            bridge.ResetStream();
            await pipeline.StartAsync(fresh.Reader, new(), token);
            while (source.Reader.TryRead(out var stale))
            {
                using (stale) await bridge.AdmitAsync(stale.External!, token);
            }
            Assert.True(bridge.TryEnqueue("ok\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            fresh.Writer.Complete();
            await pipeline.DrainAsync(token);
            Assert.Equal("ok", (await pipeline.Logs.ReadAsync(token)).Text);
            Assert.False(pipeline.Logs.TryRead(out _));
            Assert.Equal(0, bridge.PendingInputChunkCount);
            Assert.Equal(2, bridge.DroppedInputChunkCount);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFormatterThatOutlivesItsParserCannotPostIntoTheNextSession(bool pauseAtOutput)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var input = Channel.CreateBounded<ReceivedByteChunk>(8);
        await using var bridge = new BridgeLogProcessor(TimeSpan.FromSeconds(2)) { OrderInput = input.Writer.TryWrite };
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        parser.AttachBridgeLogs(bridge);
        await parser.StartAsync(input.Reader, new(), token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        try
        {
            if (pauseAtOutput)
            {
                var original = bridge.OrderedOutput!;
                bridge.OrderedOutput = line =>
                {
                    entered.TrySetResult();
                    resume.Wait(token);
                    return original(line);
                };
            }

            var old = pauseAtOutput ? "OLD\n"u8.ToArray() : "OLD"u8.ToArray();
            Assert.True(bridge.TryEnqueue(old, RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            if (pauseAtOutput) await entered.Task.WaitAsync(token);
            else while (bridge.PendingInputChunkCount != 0) await Task.Delay(1, token);
            await parser.StopAsync(token);

            var fresh = Channel.CreateBounded<ReceivedByteChunk>(8);
            bridge.OrderInput = fresh.Writer.TryWrite;
            if (pauseAtOutput) bridge.ResetStream();
            await parser.StartAsync(fresh.Reader, new(), token);
            resume.Set();
            await bridge.FlushAsync(token);
            Assert.False(parser.Logs.TryRead(out _));
            Assert.Equal(1, bridge.DroppedOutputLineCount + bridge.DroppedInputChunkCount);
            Assert.Equal(0, bridge.PendingInputChunkCount);
        }
        finally
        {
            resume.Set();
            await parser.StopAsync(CancellationToken.None);
        }
    }
}

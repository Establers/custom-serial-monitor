using System.Reflection;
using System.Text;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class BridgeDirectionFlushTests
{
    [Theory]
    [InlineData(RxDisplayMode.Hex)]
    [InlineData(RxDisplayMode.Terminal)]
    public async Task RepeatedSwitchesKeepDeviceAndExternalRecordsInOrder(RxDisplayMode mode)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        const int pairs = 1024;
        var input = Channel.CreateBounded<ReceivedByteChunk>(pairs * 2);
        await using var bridge = new BridgeLogProcessor { OrderInput = input.Writer.TryWrite };
        var parser = new LogPipeline(new EncodingDecoder(), new LineParser());
        parser.AttachBridgeLogs(bridge);
        parser.ConfigureRxDisplay(mode, 25);
        for (int i = 0; i < pairs; i++)
        {
            Assert.True(bridge.TryEnqueue(Encoding.ASCII.GetBytes($"out{i:D4}\n"), mode, RxEncodingMode.Utf8));
            Assert.True(input.Writer.TryWrite(ReceivedByteChunk.Capture(Encoding.ASCII.GetBytes($"in{i:D4}\n"))));
        }
        input.Writer.Complete();
        await parser.StartAsync(input.Reader, new(), token);
        try
        {
            int seen = 0;
            await foreach (var line in parser.Logs.ReadAllAsync(token))
            {
                if (line.RawBytes is not { Length: > 0 } bytes) continue;
                bool external = (seen & 1) == 0;
                Assert.Equal(external, line.IsExternalInput);
                // Only the device's Terminal line parser consumes the delimiter.
                var prefix = external ? "out" : "in";
                var ending = external || mode == RxDisplayMode.Hex ? "\n" : "";
                Assert.Equal($"{prefix}{seen / 2:D4}{ending}", Encoding.ASCII.GetString(bytes));
                seen++;
            }
            await parser.DrainAsync(token);
            Assert.Equal(pairs * 2, seen);
            Assert.Equal(0, bridge.PendingInputChunkCount);
            Assert.Equal(0, bridge.DroppedOutputLineCount + bridge.DroppedInputChunkCount);
        }
        finally { await parser.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateReplyAfterCancellationOrTimeoutCannotReleaseTheNextSession(bool cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        await using var bridge = new BridgeLogProcessor();
        using var old = new CancellationTokenSource();
        using var first = new BridgeLogProcessor.DirectionFlush(bridge, old.Token,
            TimeSpan.FromMilliseconds(cancel ? 5000 : 150));
        using var next = new BridgeLogProcessor.DirectionFlush(bridge, token);
        await first.WaitAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        bridge.OrderedOutput = line =>
        {
            bool initial = line.Text == "one";
            (initial ? entered : second).TrySetResult();
            (initial ? resume : finish).Wait(token);
            return true;
        };
        try
        {
            Assert.True(bridge.TryEnqueue("one\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            await entered.Task.WaitAsync(token);
            var pending = first.WaitAsync().AsTask();
            if (cancel)
            {
                old.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
            }
            else await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(token));

            Assert.True(bridge.TryEnqueue("two\n"u8.ToArray(), RxDisplayMode.Terminal, RxEncodingMode.Utf8));
            var current = next.WaitAsync().AsTask();
            resume.Set();
            await second.Task.WaitAsync(token);
            // Simulate a previously scheduled tick arriving during a new wait.
            typeof(BridgeLogProcessor.DirectionFlush).GetMethod("CheckDeadline",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(next, [null]);
            Assert.False(current.IsCompleted);
            finish.Set();
            await current.WaitAsync(token);
            await next.WaitAsync();
        }
        finally
        {
            resume.Set();
            finish.Set();
        }
    }
}

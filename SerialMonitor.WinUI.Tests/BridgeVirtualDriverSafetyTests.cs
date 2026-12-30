using System.Reflection;
using Microsoft.Win32;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

[CollectionDefinition(nameof(BridgeVirtualDriverSafetyTests), DisableParallelization = true)]
public sealed class BridgePairCollection;

[Collection(nameof(BridgeVirtualDriverSafetyTests))]
public sealed class BridgeVirtualDriverSafetyTests
{
    private static void VerifyPair()
    {
        using var names = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        foreach (var (name, suffix) in new[] { ("CNCA0", "10"), ("CNCB0", "20") })
        {
            using var endpoint = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\com0com\port\" + name);
            using var parameters = endpoint?.OpenSubKey("Device Parameters");
            Assert.Equal("com0com", endpoint?.GetValue("Service"));
            Assert.Equal(name, parameters?.GetValue("PortName"));
            Assert.Equal(name, names?.GetValue(@"\Device\com0com" + suffix));
        }
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(5, token);
    }

    [Com0comPair0Fact]
    public async Task CanceledManualBytesAreAbsentAtTheOtherEndOfTheWire()
    {
        VerifyPair();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        await serial.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await bridge.StartAsync(new() { VirtualPortName = "CNCA0", ManualTxIdleGuardMs = 0 }, new(),
            (data, _) => { first.TrySetResult(data); return Task.CompletedTask; }, token);

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        void Cancel(object? sender, ManualTxStateChangedEventArgs args)
        {
            if (args.CurrentState == ManualTxState.WaitingForBridgeIdle) waiting.Cancel();
        }
        bridge.ManualTxStateChanged += Cancel;
        Assert.Equal(ManualTransmitResult.Canceled, await bridge.QueueManualTransmitAsync(
            ct => serial.SendBytesAsync([0xA1], "", ct), waiting.Token).WaitAsync(token));
        bridge.ManualTxStateChanged -= Cancel;

        using var queued = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = (SemaphoreSlim)typeof(SerialService).GetField("_writeGate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        await gate.WaitAsync(token);
        try
        {
            var manual = bridge.QueueManualTransmitAsync(ct => serial.SendBytesAsync([0xA2], "", ct), queued.Token);
            await UntilAsync(() => serial.TxQueue.Count == 1, token);
            queued.Cancel();
            Assert.Equal(ManualTransmitResult.Canceled, await manual.WaitAsync(token));
        }
        finally { gate.Release(); }

        // Hold back propagation to the callback's linked token. Releasing
        // the driver gate must still observe the original cancellation.
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync(token);
        var pending = bridge.QueueManualTransmitAsync(ct => serial.SendBytesAsync([0x44, 0x55], "", ct), caller.Token);
        await UntilAsync(() => serial.TxQueue.Count == 1, token);
        using var registration = caller.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Wait(token);
        });
        var cancel = caller.CancelAsync();
        try
        {
            await entered.Task.WaitAsync(token);
            Assert.True(caller.IsCancellationRequested);
            Assert.Equal(0, serial.WrittenByteCount);
            gate.Release();
            Assert.Equal(ManualTransmitResult.Canceled, await pending.WaitAsync(token));
        }
        finally { release.Set(); }
        await cancel.WaitAsync(token);

        Assert.Equal(ManualTransmitResult.Sent, await bridge.QueueManualTransmitAsync(
            ct => serial.SendBytesAsync([0x5A], "", ct), token).WaitAsync(token));
        Assert.Equal(new byte[] { 0x5A }, await first.Task.WaitAsync(token));
        Assert.Equal(1, serial.WrittenByteCount);
        await bridge.StopAsync(token);
    }

    [Com0comPair0Fact]
    public async Task DirectTxRechecksCallerAndSessionEvenBeforeLinkedCancellationArrives()
    {
        VerifyPair();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var token = limit.Token;
        await using var peer = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCA0" }, new(), token);
        foreach (bool cancelSession in new[] { false, true })
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var serial = new SerialService();
            await serial.ConnectAsync(new() { PortName = "CNCB0" }, new(), lifetime.Token);
            var gate = (SemaphoreSlim)typeof(SerialService).GetField("_writeGate",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
            await gate.WaitAsync(token);
            var send = serial.SendBytesAsync([0x44, 0x55], "", caller.Token);
            await UntilAsync(() => serial.TxQueue.Count == 1, token);
            var source = cancelSession ? lifetime : caller;
            using var delay = source.Token.Register(() =>
            {
                entered.TrySetResult();
                release.Wait(token);
            });
            var cancel = source.CancelAsync();
            try
            {
                await entered.Task.WaitAsync(token);
                gate.Release();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(token));
                Assert.True(send.IsCanceled);
                Assert.Equal(0, serial.WrittenByteCount);
            }
            finally { release.Set(); }
            await cancel.WaitAsync(token);
            if (cancelSession)
            {
                await UntilAsync(() => serial.ConnectionState == SerialConnectionState.Disconnected, token);
                await serial.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
            }
            await serial.SendBytesAsync([0x5A], "", token);
            using var received = await peer.ReceivedBytes.ReadAsync(token);
            Assert.Equal(new byte[] { 0x5A }, received.Memory.ToArray());
        }
    }

    [Com0comPair0Fact]
    public async Task StopPreservesTheResultWhenThePeerHasAlreadyReceivedTheBytes()
    {
        VerifyPair();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        await using var bridge = new SerialBridgeService();
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        await bridge.StartAsync(new() { VirtualPortName = "CNCA0", ManualTxIdleGuardMs = 0 },
            new(), (_, _) => Task.CompletedTask, token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = bridge.QueueManualTransmitAsync(async ct =>
        {
            await serial.SendBytesAsync([0x5A, 0x43], "", ct);
            written.TrySetResult();
            await release.Task.WaitAsync(token);
        }, token);
        try
        {
            await written.Task.WaitAsync(token);
            // The bridge reader has accepted the actual wire bytes, while
            // its device scheduler is still awaiting the manual callback.
            await UntilAsync(() => bridge.PendingVirtualToDeviceByteCount == 2, token);
            var stop = bridge.StopAsync(token);
            Assert.False(manual.IsCompleted);
            release.SetResult();
            Assert.Equal(ManualTransmitResult.Sent, await manual.WaitAsync(token));
            await stop.WaitAsync(token);
            Assert.Equal(2, serial.WrittenByteCount);
            Assert.Equal(2, bridge.DroppedVirtualToDeviceByteCount);
        }
        finally { release.TrySetResult(); }
    }

    [Com0comPair0Fact]
    public async Task DefaultDeadlineExpiresWhileTheVirtualPortKeepsReceivingTraffic()
    {
        VerifyPair();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        var token = limit.Token;
        await using var peer = new SerialService();
        await using var bridge = new SerialBridgeService();
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        await bridge.StartAsync(new() { VirtualPortName = "CNCA0", ManualTxIdleGuardMs = 1500 },
            new(), (_, _) => Task.CompletedTask, token);
        async Task KeepBusyAsync()
        {
            Assert.True(bridge.TryEnqueueDeviceChunk(new([0x42], System.Diagnostics.Stopwatch.GetTimestamp(), false, 0)));
            using var received = await peer.ReceivedBytes.ReadAsync(token);
            Assert.Equal(new byte[] { 0x42 }, received.Memory.ToArray());
        }
        await KeepBusyAsync();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        int dispatched = 0;
        var manual = bridge.QueueManualTransmitAsync(_ =>
        {
            Interlocked.Increment(ref dispatched);
            return Task.CompletedTask;
        }, token);
        while (!manual.IsCompleted && elapsed.Elapsed.TotalSeconds < 32)
        {
            await Task.Delay(100, token);
            await KeepBusyAsync();
        }
        await Assert.ThrowsAsync<SerialQueueExpiredException>(() => manual.WaitAsync(token));
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 29.9, 35);
        Assert.Equal(0, dispatched);
        Assert.True(bridge.IsRunning);
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
        await bridge.StopAsync(token);
    }

    [Com0comPair0Fact]
    public async Task LifetimeOrIndependentWorkerCancellationRetiresWorkersAndBacklog()
    {
        VerifyPair();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(16));
        var token = limit.Token;
        await using var peer = new SerialService();
        await using var bridge = new SerialBridgeService();
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        foreach (bool independent in new[] { false, true })
        {
            using var life = CancellationTokenSource.CreateLinkedTokenSource(token);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dropped = bridge.DroppedVirtualToDeviceByteCount;
            await bridge.StartAsync(new() { VirtualPortName = "CNCA0" }, new(), async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                throw new OperationCanceledException("Independent device writer cancellation.");
            }, life.Token);
            await peer.SendBytesAsync([0x31], "", token);
            await entered.Task.WaitAsync(token);
            var manual = bridge.QueueManualTransmitAsync(_ => Task.CompletedTask, token);
            const int bytes = 1024 * 1024;
            await peer.SendBytesAsync(new byte[bytes], "", token);
            await UntilAsync(() => bridge.PendingVirtualToDeviceByteCount == bytes, token);
            if (independent) release.TrySetResult();
            else life.Cancel();
            await UntilAsync(() => !bridge.IsRunning, token);
            Assert.Equal(ManualTransmitResult.Canceled, await manual.WaitAsync(token));
            Assert.False(bridge.TryEnqueueDeviceChunk(new([1], 1, false, 0)));
            Assert.Equal(ManualTransmitResult.BridgeNotRunning,
                await bridge.QueueManualTransmitAsync(_ => Task.CompletedTask, token));
            await bridge.StopAsync(token);
            Assert.Equal(0, bridge.PendingVirtualToDeviceByteCount);
            Assert.Equal(bytes + 1L, bridge.DroppedVirtualToDeviceByteCount - dropped);
            Assert.Equal(independent, bridge.LastFaultReason is not null);
        }
    }
}

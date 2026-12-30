using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using SerialMonitor.Tools;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class Com0ComBridgeIntegrationTests
{
    [Fact]
    public async Task TwoPairs_NativeReadLimitDoesNotSplitTheLastHexPattern()
    {
        if (Environment.GetEnvironmentVariable("SERIAL_COM0COM_ROUTING_TEST") != "1") return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var device = new Win32Peer("CNCB0", 115200);
        using var partner = new Win32Peer("COM5", 115200);
        device.Open();
        partner.Open();
        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        var settings = new SerialSettings { PortName = "CNCA0", BaudRate = 115200 };
        await serial.ConnectAsync(settings, new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 40 }, token);
        bridge.ConfigureDeviceToVirtualGrouping(40);
        await bridge.StartAsync(new() { VirtualPortName = "COM4" }, settings,
            (bytes, ct) => serial.SendBytesAsync(bytes, "", ct), token);
        serial.RawBytesReceived += chunk => bridge.TryEnqueueDeviceChunk(chunk);
        serial.SetRawBridgePriorityEnabled(true);

        // One burst, a full 192-byte read and a two-byte native idle tail.
        var packet = new byte[194];
        Convert.FromHexString("DEADBEEF").CopyTo(packet, 190);
        await device.WriteAsync(packet, token);
        Assert.Equal(packet, await ReadExactlyAsync(partner, packet.Length, token));
        await WaitUntilAsync(() => bridge.DeviceToVirtualByteCount == packet.Length, token);
        Assert.Equal(1, bridge.DeviceToVirtualChunkCount);
        Assert.Equal(0, bridge.DroppedDeviceToVirtualByteCount);
        await bridge.StopAsync(token);
        while (serial.ReceivedBytes.TryRead(out var chunk)) chunk.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPairs_CanceledStopWaitsForOldManualBeforeRestart_AndNewTxStillReachesDevice(bool lateFailure)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_COM0COM_ROUTING_TEST") != "1")
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var device = new Win32Peer("CNCB0", 115200);
        using var partner = new Win32Peer("COM5", 115200);
        device.Open();
        partner.Open();
        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        var errors = new ConcurrentQueue<string>();
        serial.Error += (_, message) => errors.Enqueue(message);
        bridge.Error += (_, message) => errors.Enqueue(message);
        serial.RawBytesReceived += chunk => bridge.TryEnqueueDeviceChunk(chunk);
        var deviceSettings = new SerialSettings { PortName = "CNCA0", BaudRate = 115200 };
        var bridgeSettings = new BridgeSettings { VirtualPortName = "COM4", ManualTxIdleGuardMs = 0 };
        await serial.ConnectAsync(deviceSettings, new(), timeout.Token);
        Task StartBridgeAsync() => bridge.StartAsync(bridgeSettings, deviceSettings,
            (bytes, token) => serial.SendBytesAsync(bytes, string.Empty, token), timeout.Token);
        await StartBridgeAsync();
        serial.SetRawBridgePriorityEnabled(true);

        for (var iteration = 0; iteration < 5; iteration++)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldManual = bridge.QueueManualTransmitAsync(async _ =>
            {
                entered.TrySetResult();
                await release.Task; // Model a write that has not finished observing cancellation.
                if (lateFailure) throw new IOException("Injected late TX failure");
            }, timeout.Token);
            Task? restart = null;
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.StopAsync(stop.Token));
                Assert.False(oldManual.IsCompleted);

                restart = StartBridgeAsync();
                await Task.Delay(100, timeout.Token);
                Assert.False(restart.IsCompleted);
                Assert.False(bridge.IsRunning);
                release.TrySetResult();
                Assert.Equal(lateFailure ? ManualTransmitResult.Failed : ManualTransmitResult.Sent,
                    await oldManual.WaitAsync(timeout.Token));
                await restart.WaitAsync(timeout.Token);
                Assert.True(bridge.IsRunning);

                var manualBytes = new byte[] { 0xA1, (byte)iteration, 0xA2 };
                Assert.Equal(ManualTransmitResult.Sent, await bridge.QueueManualTransmitAsync(
                    token => serial.SendBytesAsync(manualBytes, string.Empty, token), timeout.Token)
                    .WaitAsync(timeout.Token));
                Assert.Equal(manualBytes, await ReadExactlyAsync(device, manualBytes.Length, timeout.Token));

                var deviceRx = new byte[] { 0xB1, (byte)iteration, 0xB2 };
                await device.WriteAsync(deviceRx, timeout.Token);
                Assert.Equal(deviceRx, await ReadExactlyAsync(partner, deviceRx.Length, timeout.Token));
                var externalTx = new byte[] { 0xC1, (byte)iteration, 0xC2 };
                await partner.WriteAsync(externalTx, timeout.Token);
                Assert.Equal(externalTx, await ReadExactlyAsync(device, externalTx.Length, timeout.Token));
                Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
                Assert.Null(bridge.LastError);
            }
            finally
            {
                release.TrySetResult();
                if (restart is not null)
                {
                    await Record.ExceptionAsync(() => restart.WaitAsync(timeout.Token));
                }
            }
        }

        await bridge.StopAsync(timeout.Token);
        await serial.DisconnectAsync(timeout.Token);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPairs_ForwardDeviceRxAndExternalTx_ButDoNotMirrorManualTx(bool nativeIdleTimeout)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_COM0COM_ROUTING_TEST") != "1")
        {
            return;
        }

        // CNCA0 <-> CNCB0 replaces the hardware; COM4 <-> COM5 is the bridge pair.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var device = new Win32Peer("CNCB0", 115200);
        using var partner = new Win32Peer("COM5", 115200);
        device.Open();
        partner.Open();

        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        var errors = new ConcurrentQueue<string>();
        serial.Error += (_, message) => errors.Enqueue(message);
        bridge.Error += (_, message) => errors.Enqueue(message);
        serial.RawBytesReceived += chunk => bridge.TryEnqueueDeviceChunk(chunk);
        var settings = new SerialSettings { PortName = "CNCA0", BaudRate = 115200 };
        await serial.ConnectAsync(settings, new SerialReceiveOptions
        {
            UseNativeIdleTimeout = nativeIdleTimeout,
            IdleTimeoutMs = 10
        }, timeout.Token);
        await bridge.StartAsync(
            new BridgeSettings { VirtualPortName = "COM4" },
            settings,
            (bytes, token) => serial.SendBytesAsync(bytes, string.Empty, token),
            timeout.Token);
        serial.SetRawBridgePriorityEnabled(true);

        // An additional consumer must not be able to share an occupied endpoint.
        foreach (var portName in new[] { "CNCA0", "COM4", "COM5" })
        {
            using var duplicate = new Win32Peer(portName, 115200);
            Assert.Throws<UnauthorizedAccessException>(duplicate.Open);
        }

        var random = new Random(20260828);
        var deviceRx = new byte[16 * 1024];
        var externalTx = new byte[12 * 1024];
        random.NextBytes(deviceRx);
        random.NextBytes(externalTx);
        var partnerRead = ReadExactlyAsync(partner, deviceRx.Length, timeout.Token);
        var deviceRead = ReadExactlyAsync(device, externalTx.Length, timeout.Token);
        await Task.WhenAll(
            device.WriteAsync(deviceRx, timeout.Token).AsTask(),
            partner.WriteAsync(externalTx, timeout.Token).AsTask());
        Assert.Equal(deviceRx, await partnerRead);
        Assert.Equal(externalTx, await deviceRead);

        var manualTx = new byte[] { 0xA1, 0xA2, 0xA3 };
        Assert.Equal(ManualTransmitResult.Sent, await bridge.QueueManualTransmitAsync(
            token => serial.SendBytesAsync(manualTx, string.Empty, token),
            timeout.Token));
        Assert.Equal(manualTx, await ReadExactlyAsync(device, manualTx.Length, timeout.Token));

        // Only the device's subsequent reply belongs in the external app's RX.
        var reply = new byte[] { 0xB1, 0xB2, 0xB3 };
        await device.WriteAsync(reply, timeout.Token);
        Assert.Equal(reply, await ReadExactlyAsync(partner, reply.Length, timeout.Token));
        await WaitUntilAsync(
            () => bridge.DeviceToVirtualByteCount == deviceRx.Length + reply.Length &&
                  bridge.VirtualToDeviceByteCount == externalTx.Length,
            timeout.Token);
        Assert.Equal(externalTx.Length + manualTx.Length, serial.WrittenByteCount);
        Assert.Equal(0, bridge.DroppedDeviceToVirtualByteCount);
        Assert.Equal(0, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Empty(errors);
        await bridge.StopAsync(timeout.Token);
        await serial.DisconnectAsync(timeout.Token);
    }

    [Fact]
    public async Task Com4Com5_PreservesBytesBothWays_AndArbitratesOneManualTransmit()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("SERIAL_COM0COM_TEST"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var partner = new Win32Peer("COM5", 115200);
        partner.Open();

        var deviceWrites = Channel.CreateUnbounded<byte[]>();
        var blockNextBridgeWrite = 0;
        var blockedWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlockedWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = new SerialBridgeService();
        var manualStates = new ConcurrentQueue<ManualTxState>();
        bridge.ManualTxStateChanged += (_, args) => manualStates.Enqueue(args.CurrentState);
        await bridge.StartAsync(
            new BridgeSettings
            {
                Enabled = true,
                VirtualPortName = "COM4",
                ManualTxIdleGuardMs = 25
            },
            new SerialSettings { PortName = "DEVICE", BaudRate = 115200 },
            async (bytes, cancellationToken) =>
            {
                if (Interlocked.Exchange(ref blockNextBridgeWrite, 0) == 1)
                {
                    blockedWriteEntered.TrySetResult();
                    await releaseBlockedWrite.Task.WaitAsync(cancellationToken);
                }

                await deviceWrites.Writer.WriteAsync(bytes, cancellationToken);
            },
            timeout.Token);
        partner.DiscardInBuffer();
        partner.DiscardOutBuffer();

        var random = new Random(384009600);
        var deviceToVirtual = new byte[16 * 1024];
        random.NextBytes(deviceToVirtual);
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            deviceToVirtual,
            Stopwatch.GetTimestamp(),
            false,
            0)));
        var partnerReceived = await ReadExactlyAsync(partner, deviceToVirtual.Length, timeout.Token);
        Assert.Equal(SHA256.HashData(deviceToVirtual), SHA256.HashData(partnerReceived));

        // The peer can read bytes before the bridge writer updates its counters.
        await WaitUntilAsync(() => bridge.DeviceToVirtualChunkCount == 1, timeout.Token);
        bridge.ConfigureDeviceToVirtualGrouping(25);
        var groupedWriteCountBefore = bridge.DeviceToVirtualChunkCount;
        var groupedBytes = new byte[] { 0xA0, 0xA1, 0xB0, 0xC0, 0xC1, 0xC2 };
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            groupedBytes[..2],
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            groupedBytes[2..3],
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            groupedBytes[3..],
            Stopwatch.GetTimestamp(),
            false,
            0)));

        var groupedReceived = await ReadExactlyAsync(partner, groupedBytes.Length, timeout.Token);
        Assert.Equal(groupedBytes, groupedReceived);
        await WaitUntilAsync(
            () => bridge.DeviceToVirtualChunkCount == groupedWriteCountBefore + 1,
            timeout.Token);
        Assert.Equal(groupedWriteCountBefore + 1, bridge.DeviceToVirtualChunkCount);

        bridge.ConfigureDeviceToVirtualGrouping(5_000);
        var maximumLatencyStarted = Stopwatch.GetTimestamp();
        var maximumLatencyByte = new byte[] { 0xD0 };
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            maximumLatencyByte,
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.Equal(
            maximumLatencyByte,
            await ReadExactlyAsync(partner, maximumLatencyByte.Length, timeout.Token));
        await WaitUntilAsync(
            () => bridge.DeviceToVirtualChunkCount == groupedWriteCountBefore + 2,
            timeout.Token);
        Assert.True(Stopwatch.GetElapsedTime(maximumLatencyStarted) < TimeSpan.FromSeconds(2));

        var configurationSwitchWriteCountBefore = bridge.DeviceToVirtualChunkCount;
        var configurationSwitchStarted = Stopwatch.GetTimestamp();
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            new byte[] { 0xE0 },
            Stopwatch.GetTimestamp(),
            false,
            0)));
        bridge.ConfigureDeviceToVirtualGrouping(0);
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            new byte[] { 0xE1 },
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.Equal(
            new byte[] { 0xE0, 0xE1 },
            await ReadExactlyAsync(partner, 2, timeout.Token));
        await WaitUntilAsync(
            () => bridge.DeviceToVirtualChunkCount == configurationSwitchWriteCountBefore + 2,
            timeout.Token);
        Assert.True(Stopwatch.GetElapsedTime(configurationSwitchStarted) < TimeSpan.FromSeconds(2));

        var virtualToDevice = new byte[12 * 1024];
        random.NextBytes(virtualToDevice);
        await partner.WriteAsync(virtualToDevice, timeout.Token);
        var deviceReceived = await ReadChannelBytesExactlyAsync(
            deviceWrites.Reader,
            virtualToDevice.Length,
            timeout.Token);
        Assert.Equal(SHA256.HashData(virtualToDevice), SHA256.HashData(deviceReceived));

        Volatile.Write(ref blockNextBridgeWrite, 1);
        await partner.WriteAsync(new byte[] { 0xA1, 0xA2, 0xA3 }, timeout.Token);
        await blockedWriteEntered.Task.WaitAsync(timeout.Token);

        var manualSendCount = 0;
        var firstManual = bridge.QueueManualTransmitAsync(
            _ =>
            {
                Interlocked.Increment(ref manualSendCount);
                return Task.CompletedTask;
            },
            timeout.Token);
        Assert.Equal(ManualTxState.WaitingForBridgeIdle, manualStates.Last());
        await Task.Delay(10, timeout.Token);
        Assert.Equal(ManualTxState.WaitingForBridgeIdle, bridge.ManualTxState);

        var secondManual = await bridge.QueueManualTransmitAsync(
            _ => Task.CompletedTask,
            timeout.Token);
        Assert.Equal(ManualTransmitResult.Busy, secondManual);

        releaseBlockedWrite.TrySetResult();
        Assert.Equal(ManualTransmitResult.Sent, await firstManual.WaitAsync(timeout.Token));
        Assert.Equal(new byte[] { 0xA1, 0xA2, 0xA3 },
            await ReadChannelBytesExactlyAsync(deviceWrites.Reader, 3, timeout.Token));
        Assert.Equal(1, Volatile.Read(ref manualSendCount));
        Assert.Equal(ManualTxState.Idle, bridge.ManualTxState);
        await WaitUntilAsync(() => manualStates.Last() == ManualTxState.Idle, timeout.Token);
        Assert.Equal(
            new[]
            {
                ManualTxState.WaitingForBridgeIdle,
                ManualTxState.Sending,
                ManualTxState.Idle
            },
            manualStates.ToArray());
        Assert.Equal(0, bridge.DroppedDeviceToVirtualByteCount);
        Assert.Equal(0, bridge.DroppedVirtualToDeviceByteCount);

        // Hold F2 after the virtual read, before forwarding. Stop must count
        // exactly the one unforwarded byte, regardless of scheduler timing.
        blockedWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseBlockedWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref blockNextBridgeWrite, 1);
        await partner.WriteAsync(new byte[] { 0xF2 }, timeout.Token);
        await blockedWriteEntered.Task.WaitAsync(timeout.Token);
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            new byte[] { 0xF1 },
            Stopwatch.GetTimestamp(),
            false,
            0)));
        var canceledManualSendCount = 0;
        var canceledManual = bridge.QueueManualTransmitAsync(
            _ =>
            {
                Interlocked.Increment(ref canceledManualSendCount);
                return Task.CompletedTask;
            },
            timeout.Token);
        await bridge.StopAsync(timeout.Token);
        Assert.Equal(ManualTransmitResult.Canceled, await canceledManual.WaitAsync(timeout.Token));
        Assert.Equal(0, Volatile.Read(ref canceledManualSendCount));
        Assert.Equal(virtualToDevice.Length + 3, bridge.VirtualToDeviceByteCount);
        Assert.Equal(1, bridge.DroppedVirtualToDeviceByteCount);
        Assert.Equal(1, bridge.DroppedVirtualToDeviceChunkCount);
        Assert.Equal(0, bridge.PendingVirtualToDeviceByteCount);
        Assert.False(deviceWrites.Reader.TryPeek(out _));
        Assert.Equal(0, bridge.QueueOverflowCount);
        Assert.Null(bridge.LastFaultReason);
    }

    [Fact]
    public async Task Com4Com5_HexFirstThenTerminal_DoesNotKeepGroupingDelayOnRawWrites()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("SERIAL_COM0COM_TEST"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var partner = new Win32Peer("COM5", 115200);
        partner.Open();

        await using var bridge = new SerialBridgeService();
        bridge.ConfigureDeviceToVirtualGrouping(5_000);
        await bridge.StartAsync(
            new BridgeSettings
            {
                Enabled = true,
                VirtualPortName = "COM4"
            },
            new SerialSettings { PortName = "DEVICE", BaudRate = 115200 },
            (_, _) => Task.CompletedTask,
            timeout.Token);
        partner.DiscardInBuffer();

        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            new byte[] { 0xA0 },
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.Equal(new byte[] { 0xA0 }, await ReadExactlyAsync(partner, 1, timeout.Token));
        await WaitUntilAsync(() => bridge.DeviceToVirtualChunkCount == 1, timeout.Token);
        var firstGroupedDelayMs = bridge.LastDeviceToVirtualDelayMs;
        Assert.True(firstGroupedDelayMs >= 50);

        bridge.ConfigureDeviceToVirtualGrouping(0);
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
            new byte[] { 0xB0 },
            Stopwatch.GetTimestamp(),
            false,
            0)));
        Assert.Equal(new byte[] { 0xB0 }, await ReadExactlyAsync(partner, 1, timeout.Token));
        await WaitUntilAsync(() => bridge.DeviceToVirtualChunkCount == 2, timeout.Token);
        Assert.True(bridge.LastDeviceToVirtualDelayMs < firstGroupedDelayMs / 2);

        await bridge.StopAsync(timeout.Token);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(4, 2)]
    [InlineData(5_000, 1)]
    public async Task Com4Com5_QueuedBacklog_GroupsByReceiveTimestamps(int groupTimeoutMs, int groupCount)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_COM0COM_TEST") != "1")
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var partner = new Win32Peer("COM5", 115200);
        partner.Open();
        await using var bridge = new SerialBridgeService();
        var errors = new ConcurrentQueue<string>();
        bridge.Error += (_, message) => errors.Enqueue(message);
        using var resumeWriter = new ManualResetEventSlim();
        var writerPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseStarted = 0;
        EventHandler pauseAfterFirstWrite = (_, _) =>
        {
            if (bridge.DeviceToVirtualChunkCount == 1 &&
                Interlocked.CompareExchange(ref pauseStarted, 1, 0) == 0)
            {
                // Pause only the test writer so the entire backlog exists before it resumes.
                writerPaused.TrySetResult();
                resumeWriter.Wait(timeout.Token);
            }
        };
        bridge.StatusChanged += pauseAfterFirstWrite;
        try
        {
            await bridge.StartAsync(
                new BridgeSettings { VirtualPortName = "COM4" },
                new SerialSettings { PortName = "DEVICE", BaudRate = 115200 },
                (_, _) => Task.CompletedTask,
                timeout.Token);
            Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(
                new byte[] { 0xF0 }, Stopwatch.GetTimestamp(), false, 0)));
            await writerPaused.Task.WaitAsync(timeout.Token);
            Assert.Equal(new byte[] { 0xF0 }, await ReadExactlyAsync(partner, 1, timeout.Token));

            bridge.ConfigureDeviceToVirtualGrouping(groupTimeoutMs);
            var sourceStart = Stopwatch.GetTimestamp();
            var expected = new List<byte>();
            for (var group = 0; group < groupCount; group++)
            {
                for (var fragment = 0; fragment < 3; fragment++)
                {
                    var bytes = new byte[] { (byte)(0xA0 + group), (byte)fragment };
                    expected.AddRange(bytes);
                    var receivedAt = sourceStart +
                        (group * 10 + fragment) * Stopwatch.Frequency / 1000;
                    Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(bytes, receivedAt, false, 0)));
                }
            }

            // Let both the idle and maximum-latency deadlines expire while RX stays queued.
            await Task.Delay(150, timeout.Token);
            resumeWriter.Set();
            Assert.Equal(expected.ToArray(), await ReadExactlyAsync(partner, expected.Count, timeout.Token));
            await WaitUntilAsync(() => bridge.DeviceToVirtualByteCount == expected.Count + 1, timeout.Token);
            Assert.Equal(groupCount + 1, bridge.DeviceToVirtualChunkCount);
            Assert.Equal(0, bridge.DroppedDeviceToVirtualByteCount);
            Assert.Equal(0, bridge.QueueOverflowCount);
            Assert.Null(bridge.LastFaultReason);
            Assert.Empty(errors);
        }
        finally
        {
            resumeWriter.Set();
            bridge.StatusChanged -= pauseAfterFirstWrite;
        }

        await bridge.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task Com4Com5_QueueOverflowFaultsBridgeImmediately()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SERIAL_COM0COM_TEST"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var partner = new Win32Peer("COM5", 115200);
        partner.Open();
        await using var bridge = new SerialBridgeService();
        await bridge.StartAsync(
            new BridgeSettings
            {
                Enabled = true,
                VirtualPortName = "COM4",
                MaxQueuedChunks = 1,
                MaxQueuedBytes = 64 * 1024
            },
            new SerialSettings { PortName = "DEVICE", BaudRate = 115200 },
            (_, _) => Task.CompletedTask,
            timeout.Token);
        partner.DiscardInBuffer();

        // Explicit timed replay holds the writer at the synthetic future
        // timestamp. The normal raw path deliberately ignores that delay.
        bridge.ConfigureDeviceToVirtualGrouping(1);
        var now = Stopwatch.GetTimestamp();
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(new byte[] { 1 }, now, false, 0)));
        Assert.Equal(new byte[] { 1 }, await ReadExactlyAsync(partner, 1, timeout.Token));

        var farFuture = now + Stopwatch.Frequency * 10;
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(new byte[] { 2 }, farFuture, false, 0)));
        await WaitUntilAsync(() => bridge.PendingDeviceToVirtualChunkCount == 0, timeout.Token);
        Assert.True(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(new byte[] { 3 }, farFuture + 1, false, 0)));

        var started = Stopwatch.GetTimestamp();
        Assert.False(bridge.TryEnqueueDeviceChunk(new BridgeRxChunk(new byte[] { 4 }, farFuture + 2, false, 0)));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(50));
        Assert.False(bridge.IsRunning);
        Assert.Equal("Bridge stopped: virtual COM consumer too slow", bridge.LastFaultReason);
        Assert.Equal(1, bridge.QueueOverflowCount);
        Assert.True(partner.IsOpen);
    }

    private static async Task<byte[]> ReadExactlyAsync(
        Win32Peer port,
        int byteCount,
        CancellationToken cancellationToken)
    {
        var result = new byte[byteCount];
        var offset = 0;
        while (offset < result.Length)
        {
            offset += await port.ReadAsync(result.AsMemory(offset), cancellationToken);
        }

        return result;
    }

    private static async Task<byte[]> ReadChannelBytesExactlyAsync(
        ChannelReader<byte[]> reader,
        int byteCount,
        CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(byteCount);
        while (stream.Length < byteCount)
        {
            var chunk = await reader.ReadAsync(cancellationToken);
            await stream.WriteAsync(chunk, cancellationToken);
        }

        Assert.Equal(byteCount, stream.Length);
        return stream.ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(5, cancellationToken);
        }
    }
}

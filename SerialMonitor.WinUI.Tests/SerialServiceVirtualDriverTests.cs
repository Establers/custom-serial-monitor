using System.Runtime.CompilerServices;
using System.Reflection;
using System.Diagnostics;
using Microsoft.Win32;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

// Explicit opt-in prevents CI and ordinary test runs from opening any ports.
// This fixture only permits the registry-verified com0com emulator pair 0;
// environment variables cannot redirect it to a physical device.
public sealed class SerialServiceVirtualDriverTests(ITestOutputHelper output)
{
    [Com0comPair0Fact]
    public async Task ValidReplyDuringCtsStallCannotVerifyTheSubsequentModbusReadback()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0", RtsEnable = true }, new(), token);
        await master.ConnectAsync(new() { PortName = "CNCA0", Handshake = SerialHandshakeMode.Rts }, new(), token);
        master.SetTransmitMode(SerialTransmitMode.DirectTest);
        await using var monitor = new ModbusRtuMonitorService(master);
        var write = monitor.WriteAsync(new() { Quantity = 1, TimeoutMs = 1500 }, 0, new ushort[] { 42 }, token);
        var request = await ReadBytesAsync(peer, 8, token);
        Assert.Equal("01060000002A0815", Convert.ToHexString(request));
        await peer.SetControlLineAsync(SerialControlLine.Rts, false, peer.ReceiveSessionGeneration, token);
        var port = GetOpenPort(master);
        await WaitUntilAsync(() => !port.CreateControlLinePort().ReadInputs().Cts, token);
        await peer.SendBytesAsync(request, "", token);
        await WaitUntilAsync(() => master.ReceivedByteCount == 8 && port.PendingBytes > 0, token);

        // Valid CRC and matching value, but FC03 has not reached the device yet.
        await peer.SendBytesAsync(Convert.FromHexString("010302002A399B"), "", token);
        await WaitUntilAsync(() => master.ReceivedByteCount == 15, token);
        Assert.Equal(8, peer.ReceivedByteCount);
        await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
        Assert.Equal("010300000001840A", Convert.ToHexString(await ReadBytesAsync(peer, 8, token)));
        await Assert.ThrowsAsync<ModbusExchangeException>(() => write.WaitAsync(token));
        Assert.Equal(ModbusWriteState.NotVerified, monitor.GetSnapshot().WriteState);
        Assert.False(monitor.GetSnapshot().ValuesCurrent);
        Assert.False(master.IsConnected);
    }

    [Com0comPair0Fact]
    public async Task ContinuousIntervalReadsPreserveFullChunksAndShortIdleAfterBaudChange()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var rx = new SerialService();
        await using var tx = new SerialService();
        await rx.ConnectAsync(new() { PortName = "CNCA0" },
            new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 40 }, token);
        await tx.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        foreach (int baud in new[] { 115200, 57600 })
        {
            await rx.ChangeBaudRateAsync(baud, token);
            await tx.ChangeBaudRateAsync(baud, token);
            int limit = Win32SerialTransport.ReadLimit(40, baud, 65536);
            foreach (int length in new[] { 256, limit, 1024, 4096 })
            {
                var bytes = new byte[length];
                new Random(length).NextBytes(bytes);
                await tx.SendBytesAsync(bytes, "", token);
                int offset = 0;
                while (offset < length)
                {
                    using var chunk = await rx.ReceivedBytes.ReadAsync(token);
                    int expected = Math.Min(length - offset, limit);
                    Assert.Equal(expected, chunk.Length);
                    Assert.Equal(expected < limit, chunk.EndsAtNativeIdleBoundary);
                    Assert.True(chunk.Memory.Span.SequenceEqual(bytes.AsSpan(offset, expected)));
                    offset += expected;
                }
            }
        }
    }

    [Com0comPair0Fact]
    public async Task DriverWithoutEventSupportStillReceivesAndCancelsAnIdleRead()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var reader = new Win32SerialTransport(new() { PortName = "CNCA0" }, new());
        reader.Open();
        // com0com implements WaitCommEvent. Simulate the selected fallback
        // while keeping queue inspection and ReadFile on the real driver.
        typeof(Win32SerialTransport).GetField("_poll", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(reader, true);
        Assert.True(reader.UsesPolling);
        await using var sender = new SerialService();
        await sender.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        var waiting = Task.Run(() => reader.ReadNativeCompletion(token), token);
        await Task.Delay(50, token);
        await sender.SendBytesAsync([0x7F], "", token);
        var read = await waiting;
        Assert.Equal(new byte[] { 0x7F }, read.Bytes.ToArray());
        Assert.InRange(read.FirstObserved, 1, read.CompletedTimestamp);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var idle = Task.Run(() => reader.ReadNativeCompletion(stop.Token), token);
        stop.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle.WaitAsync(TimeSpan.FromSeconds(2), token));
    }

    [Com0comPair0Fact]
    public async Task LargePhysicalSendsDoNotAllocateMockTextAndCancelBeforeDispatch()
    {
        VerifyEmulatorEndpoint("CNCA0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "CNCA0" }, new(), token);
        var gate = (SemaphoreSlim)typeof(SerialService).GetField("_writeGate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        byte[] large = new byte[1024 * 1024];
        await gate.WaitAsync(token);
        try
        {
            await CheckAsync(ct => serial.SendBridgeBytesAsync(large, ct));
            await CheckAsync(ct => serial.SendTerminalInputAsync(large, serial.ReceiveSessionGeneration, ct));
            await using var lease = serial.AcquireExclusiveSession("wire");
            await CheckAsync(ct => lease.SendAsync(large, ct));
            Assert.False(serial.IsTxHeld);
            Assert.Equal(0, serial.WrittenByteCount);
        }
        finally { gate.Release(); }

        async Task CheckAsync(Func<CancellationToken, Task> start)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var pending = start(cancel.Token);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
            Assert.True(allocated < 512 * 1024, $"Allocated {allocated:N0} bytes before dispatch.");
            output.WriteLine($"1 MiB request, caller allocations before dispatch: {allocated:N0} B.");
        }
    }

    [Com0comPair0Fact]
    public async Task CancelBetweenNativeWritesHoldsTxButKeepsRxAndRequiresExplicitReconnect()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var sender = new SerialService();
        await using var peer = new SerialService();
        var settings = new SerialSettings { PortName = "CNCA0" };
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        await sender.ConnectAsync(settings, new(), token);
        var generation = sender.ReceiveSessionGeneration;
        var port = GetOpenPort(sender);
        // Pause immediately after a real, successful first WriteFile. The
        // remainder and the second command must never reach the peer.
        var field = typeof(Win32SerialTransport).GetField("_writePart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = (Func<ReadOnlyMemory<byte>, CancellationToken, int>)field.GetValue(port)!;
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        field.SetValue(port, new Func<ReadOnlyMemory<byte>, CancellationToken, int>((part, ct) =>
        {
            int bytes = write(part, ct);
            entered.TrySetResult(bytes);
            release.Wait(token);
            return bytes;
        }));
        var payload = new byte[32 * 1024];
        new Random(83).NextBytes(payload);
        var first = sender.SendBytesAsync(payload, "", cancel.Token);
        int confirmed;
        Task queued;
        try
        {
            confirmed = await entered.Task.WaitAsync(token);
            Assert.InRange(confirmed, 1, payload.Length - 1);
            queued = sender.SendBytesAsync([0x91], "", token);
            cancel.Cancel();
            Assert.False(first.IsCompleted);
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAsync<SerialTxBlockedException>(() => queued);
        Assert.True(sender.IsConnected);
        Assert.True(sender.IsTxHeld);
        Assert.Equal(confirmed, sender.WrittenByteCount);
        Assert.Equal(payload[..confirmed], await ReadBytesAsync(peer, confirmed, token));
        await Assert.ThrowsAsync<SerialTxBlockedException>(() => sender.SendBytesAsync([0x92], "", token));
        Assert.Throws<SerialTxBlockedException>(() => sender.AcquireExclusiveSession("Modbus"));
        await AssertNoRxAsync(peer, token);
        await peer.SendBytesAsync([0x55], "", token);
        Assert.Equal(new byte[] { 0x55 }, await ReadBytesAsync(sender, 1, token));
        await sender.DisconnectAsync(token);
        await Assert.ThrowsAsync<SerialTxBlockedException>(() => sender.ReconnectAsync(settings, new(), token));
        Assert.Equal(generation, sender.ReceiveSessionGeneration);
        Assert.True(sender.IsTxHeld);
        await sender.ConnectAsync(settings, new(), token);
        Assert.False(sender.IsTxHeld);
        Assert.Null(sender.LastError);
        await sender.SendBytesAsync([0x93], "", token);
        Assert.Equal(new byte[] { 0x93 }, await ReadBytesAsync(peer, 1, token));
        Assert.Equal(confirmed + 1, sender.WrittenByteCount);
    }

    [Com0comPair0Fact]
    public async Task CtsPausePreservesFifoAndRejectsConcurrentDriverChanges()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var ports = await SerialService.ScanPortsAsync(token);
        Assert.Contains("CNCA0", ports);
        Assert.Contains("CNCB0", ports);
        await using var peer = new SerialService();
        await using var sender = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        await sender.ConnectAsync(new() { PortName = "CNCA0", Handshake = SerialHandshakeMode.Rts }, new(), token);
        var generation = sender.ReceiveSessionGeneration;
        await WaitUntilAsync(() => sender.ControlLineStatus.Cts == false, token);
        var first = sender.SendBytesAsync([1, 2], "", token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var skipped = sender.SendBytesAsync([3], "", cancel.Token);
        var last = sender.SendBytesAsync([4, 5], "", token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.ChangeBaudRateAsync(57600, token).WaitAsync(TimeSpan.FromMilliseconds(500), token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.ConfigureAsync(sender.AppliedConfiguration! with { DataBits = 7 }, generation, token)
                .WaitAsync(TimeSpan.FromMilliseconds(500), token));
        await Task.Delay(1500, token);
        Assert.False(first.IsCompleted);
        Assert.False(last.IsCompleted);
        Assert.Equal(0, peer.ReceivedByteCount);
        await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
        await Task.WhenAll(first, last);
        Assert.Equal(new byte[] { 1, 2, 4, 5 }, await ReadBytesAsync(peer, 4, token));
        Assert.Equal(4, sender.WrittenByteCount);
        Assert.Equal(57600, await sender.ChangeBaudRateAsync(57600, token));
        Assert.Equal(generation, sender.ReceiveSessionGeneration);
    }

    [Com0comPair0Fact]
    public async Task RealWriteTimeoutDoesNotFaultConnectionOrResendWhenCtsReturns()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var sender = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        await sender.ConnectAsync(new() { PortName = "CNCA0", Handshake = SerialHandshakeMode.Rts }, new(), token);
        var generation = sender.ReceiveSessionGeneration;
        var error = await Assert.ThrowsAsync<SerialWriteTimeoutException>(() => sender.SendBytesAsync([1], "", token));
        Assert.Equal(0, error.Written);
        Assert.True(sender.IsConnected);
        Assert.False(sender.IsTxHeld);
        Assert.Equal(error.Message, sender.LastError);
        await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
        await sender.SendBytesAsync([2], "", token);
        Assert.Equal(new byte[] { 2 }, await ReadBytesAsync(peer, 1, token));
        await AssertNoRxAsync(peer, token);
        Assert.Equal(1, sender.WrittenByteCount);
        Assert.Null(sender.LastError);
        Assert.Equal(generation, sender.ReceiveSessionGeneration);
    }

    [Com0comPair0Fact]
    public async Task Win32TransfersBinaryBothWaysAndCanReopenAfterDisconnect()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await using var first = new SerialService();
        await using var second = new SerialService();
        var payload = new byte[128 * 1024];
        var reply = new byte[256 * 1024];
        var random = new Random(107);
        random.NextBytes(payload);
        random.NextBytes(reply);
        await second.ConnectAsync(new() { PortName = "CNCB0" }, new(), token);
        for (var round = 0; round < 3; round++)
        {
            await first.ConnectAsync(new() { PortName = "CNCA0" }, new(), token);
            var readFirst = ReadBytesAsync(first, reply.Length, token);
            var readSecond = ReadBytesAsync(second, payload.Length, token);
            await Task.WhenAll(first.SendBytesAsync(payload, "", token), second.SendBytesAsync(reply, "", token));
            Assert.Equal(reply, await readFirst);
            Assert.Equal(payload, await readSecond);
            Assert.Equal(0, first.SerialOverrunErrorCount + second.SerialOverrunErrorCount);
            await first.DisconnectAsync(token).WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        Assert.Equal(3 * payload.Length, second.ReceivedByteCount);
        Assert.Equal(3 * reply.Length, second.WrittenByteCount);
    }

    [Com0comPair0Fact]
    public async Task Win32KeepsTheSessionAcrossBaudControlLineAndFormatChanges()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var serial = new SerialService();
        await using var peer = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0", DtrEnable = true, RtsEnable = true }, new(), token);
        await serial.ConnectAsync(new() { PortName = "CNCA0", RtsToggleOnTransmit = true },
            new() { UseNativeIdleTimeout = true, IdleTimeoutMs = 10 }, token);
        var generation = serial.ReceiveSessionGeneration;
        Assert.Equal(57600, await serial.ChangeBaudRateAsync(57600, token));
        await WaitUntilAsync(() => serial.ControlLineStatus.Rts == SerialControlLineMode.Toggle, token);
        await serial.SetRtsToggleAsync(false, generation, token);
        await serial.SetControlLineAsync(SerialControlLine.Rts, true, generation, token);
        await serial.SetControlLineAsync(SerialControlLine.Dtr, true, generation, token);
        await WaitUntilAsync(() => peer.ControlLineStatus.Cts == true && peer.ControlLineStatus.Dsr == true, token);
        var original = serial.AppliedConfiguration! with { BaudRate = 115200 };
        foreach (var handshake in Enum.GetValues<SerialHandshakeMode>())
        {
            var changed = original with { DataBits = 7, Parity = SerialParityMode.Even,
                StopBits = SerialStopBitsMode.Two, Handshake = handshake };
            Assert.Equal(changed, await serial.ConfigureAsync(changed, generation, token));
        }
        await serial.ConfigureAsync(original, generation, token);
        byte[] expected = [0, 0x11, 0x13, 0x55, 0xAA, 0xFF];
        await peer.SendBytesAsync(expected, "", token);
        var chunk = await serial.ReceivedBytes.ReadAsync(token);
        Assert.Equal(expected, chunk.Bytes);
        Assert.True(chunk.EndsAtNativeIdleBoundary);
        Assert.True(chunk.ReceivedTimestamp > 0);
        Assert.Equal(generation, serial.ReceiveSessionGeneration);
    }

    [Com0comPair0Fact]
    public async Task Win32DisconnectRetiresBlockedTxAndPendingRxBeforeReopen()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var service = new SerialService();
        await using var peer = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0", RtsEnable = false }, new(), token);
        for (var i = 0; i < 20; i++)
        {
            await service.ConnectAsync(new() { PortName = "CNCA0",
                Handshake = SerialHandshakeMode.Rts }, new(), token);
            await WaitUntilAsync(() => service.ControlLineStatus.Cts == false, token);
            var sending = service.SendBytesAsync(new byte[512 * 1024], "", token);
            await Task.Delay(80, token);
            Assert.False(sending.IsCompleted);
            await service.DisconnectAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            Assert.Equal(SerialConnectionState.Disconnected, service.ConnectionState);
        }
        Assert.Equal(0, peer.ReceivedByteCount);
    }

    [Com0comPair0Fact]
    public async Task SerialSettingsReachTheWindowsDriverForEveryFrameAndHandshakeOption()
    {
        VerifyEmulatorEndpoint("CNCA0");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cases = new List<SerialSettings>();
        foreach (var baud in new[] { 300, 1200, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 250000, 460800, 921600, 1000000 })
            cases.Add(new() { BaudRate = baud });
        foreach (var dataBits in new[] { 5, 6, 7, 8 })
            cases.Add(new() { DataBits = dataBits });
        foreach (var parity in Enum.GetValues<SerialParityMode>())
            cases.Add(new() { Parity = parity });
        foreach (var stopBits in Enum.GetValues<SerialStopBitsMode>())
            cases.Add(new() { DataBits = stopBits == SerialStopBitsMode.OnePointFive ? 5 : 8, StopBits = stopBits });
        foreach (var handshake in Enum.GetValues<SerialHandshakeMode>())
        foreach (var dtr in new[] { false, true })
        foreach (var rts in new[] { false, true })
            cases.Add(new() { Handshake = handshake, DtrEnable = dtr, RtsEnable = rts });

        foreach (var settings in cases)
        {
            settings.PortName = "CNCA0";
            await using var service = new SerialService();
            await service.ConnectAsync(settings, new(), cancellation.Token);
            var port = GetOpenPort(service);
            // This reads GetCommState on the open Windows handle, rather than
            // merely checking the values cached before Open().
            Assert.Equal(settings.BaudRate, port.ReadOpenPortBaudRate());
            var actual = port.ReadConfiguration();
            Assert.Equal(settings.DataBits, actual.DataBits);
            Assert.Equal(settings.Parity, actual.Parity);
            Assert.Equal(settings.StopBits, actual.StopBits);
            Assert.Equal(settings.Handshake, actual.Handshake);
            if (!UsesDtrHandshake(settings.Handshake)) Assert.Equal(settings.DtrEnable, actual.DtrEnable);
            if (!UsesRtsHandshake(settings.Handshake)) Assert.Equal(settings.RtsEnable, actual.RtsEnable);
        }
    }

    [Com0comPair0Fact]
    public async Task HardwareHandshakePausesAndResumesActualTransmission()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var handshake in Enum.GetValues<SerialHandshakeMode>().Where(mode => UsesDtrHandshake(mode) || UsesRtsHandshake(mode)))
        {
            await using var peer = new SerialService();
            await using var sender = new SerialService();
            await peer.ConnectAsync(new() { PortName = "CNCB0", DtrEnable = true, RtsEnable = true }, new(), cancellation.Token);
            await sender.ConnectAsync(new() { PortName = "CNCA0", Handshake = handshake }, new(), cancellation.Token);
            var generation = peer.ReceiveSessionGeneration;
            var senderPort = GetOpenPort(sender);
            byte[] before = [0x41, 0x42, 0x43];
            await sender.SendBytesAsync(before, "", cancellation.Token);
            Assert.Equal(before, await ReadBytesAsync(peer, before.Length, cancellation.Token));

            if (UsesRtsHandshake(handshake)) await peer.SetControlLineAsync(SerialControlLine.Rts, false, generation, cancellation.Token);
            if (UsesDtrHandshake(handshake)) await peer.SetControlLineAsync(SerialControlLine.Dtr, false, generation, cancellation.Token);
            await WaitUntilAsync(() => (!UsesRtsHandshake(handshake) || !senderPort.CreateControlLinePort().ReadInputs().Cts) &&
                (!UsesDtrHandshake(handshake) || !senderPort.CreateControlLinePort().ReadInputs().Dsr), cancellation.Token);
            byte[] paused = [0x44, 0x45, 0x46];
            var blocked = sender.SendBytesAsync(paused, "", cancellation.Token);
            await AssertNoRxAsync(peer, cancellation.Token);

            await peer.SetControlLineAsync(SerialControlLine.Rts, true, generation, cancellation.Token);
            await peer.SetControlLineAsync(SerialControlLine.Dtr, true, generation, cancellation.Token);
            await blocked;
            Assert.Equal(paused, await ReadBytesAsync(peer, paused.Length, cancellation.Token));
        }
    }

    [Com0comPair0Fact]
    public async Task SoftwareHandshakeConsumesXoffAndXonAndResumesQueuedTransmission()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var handshake in new[] { SerialHandshakeMode.XOn, SerialHandshakeMode.RtsXOn, SerialHandshakeMode.DtrXOn, SerialHandshakeMode.DtrRtsXOn })
        {
            await using var peer = new SerialService();
            await using var sender = new SerialService();
            await peer.ConnectAsync(new() { PortName = "CNCB0", DtrEnable = true, RtsEnable = true }, new(), cancellation.Token);
            await sender.ConnectAsync(new() { PortName = "CNCA0", Handshake = handshake }, new(), cancellation.Token);
            await peer.SendBytesAsync([0x13], "", cancellation.Token);
            await WaitUntilAsync(() => GetOpenPort(peer).BytesToWrite == 0, cancellation.Token);
            await Task.Delay(100, cancellation.Token);
            byte[] payload = [0x41, 0x42, 0x43];
            var blocked = sender.SendBytesAsync(payload, "", cancellation.Token);
            await AssertNoRxAsync(peer, cancellation.Token);
            await peer.SendBytesAsync([0x11], "", cancellation.Token);
            await blocked;
            Assert.Equal(payload, await ReadBytesAsync(peer, payload.Length, cancellation.Token));
            Assert.False(sender.ReceivedBytes.TryRead(out _));
        }
    }

    [Com0comPair0Fact]
    public async Task TxEndingOptionsProduceExactBytesAndCanChangeWithoutReconnecting()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var sender = new SerialService();
        await using var peer = new SerialService();
        await sender.ConnectAsync(new() { PortName = "CNCA0" }, new(), cancellation.Token);
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), cancellation.Token);
        var generation = sender.ReceiveSessionGeneration;
        foreach (var (ending, suffix) in new[]
        {
            (TxLineEndingMode.None, ""), (TxLineEndingMode.Cr, "\r"),
            (TxLineEndingMode.Lf, "\n"), (TxLineEndingMode.Crlf, "\r\n")
        })
        {
            await sender.SendAsync(new("test", "STATUS") { LineEndingMode = ending }, cancellation.Token);
            var expected = System.Text.Encoding.UTF8.GetBytes("STATUS" + suffix);
            Assert.Equal(expected, await ReadBytesAsync(peer, expected.Length, cancellation.Token));
            Assert.Equal(generation, sender.ReceiveSessionGeneration);
            await AssertNoRxAsync(peer, cancellation.Token);
        }
    }

    [Com0comPair0Fact]
    public async Task ExistingWindowsHandlesKeepBinaryRxAndTxAfterLiveBaudChange()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using (var pair = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\COM0COM\0000\Device Parameters"))
            Assert.Equal(0, pair?.GetValue("PortNum"));

        await using var first = new SerialService();
        await using var second = new SerialService();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await first.ConnectAsync(new SerialSettings { PortName = "CNCA0", BaudRate = 115200 }, new(), cancellation.Token);
        await second.ConnectAsync(new SerialSettings { PortName = "CNCB0", BaudRate = 115200 }, new(), cancellation.Token);
        var firstGeneration = first.ReceiveSessionGeneration;
        var secondGeneration = second.ReceiveSessionGeneration;
        var firstChannel = first.ReceivedBytes;
        var secondChannel = second.ReceivedBytes;
        var firstPort = GetOpenPort(first);
        var secondPort = GetOpenPort(second);
        Assert.Equal(115200, firstPort.ReadOpenPortBaudRate());
        Assert.Equal(115200, secondPort.ReadOpenPortBaudRate());

        byte[] request = [0x01, 0x03, 0x00, 0xFF, 0x80, 0x0D, 0x0A, 0x00];
        await first.SendBytesAsync(request, "", cancellation.Token);
        Assert.Equal(request, await ReadBytesAsync(second, request.Length, cancellation.Token));
        var firstWritten = first.WrittenByteCount;
        var secondReceived = second.ReceivedByteCount;

        Assert.Equal(57600, await first.ChangeBaudRateAsync(57600, cancellation.Token));
        Assert.Equal(57600, await second.ChangeBaudRateAsync(57600, cancellation.Token));
        Assert.Equal(57600, firstPort.ReadOpenPortBaudRate());
        Assert.Equal(57600, secondPort.ReadOpenPortBaudRate());
        Assert.Same(firstPort, GetOpenPort(first));
        Assert.Same(secondPort, GetOpenPort(second));
        Assert.Equal(firstGeneration, first.ReceiveSessionGeneration);
        Assert.Equal(secondGeneration, second.ReceiveSessionGeneration);
        Assert.Same(firstChannel, first.ReceivedBytes);
        Assert.Same(secondChannel, second.ReceivedBytes);
        Assert.Equal(firstWritten, first.WrittenByteCount);
        Assert.Equal(secondReceived, second.ReceivedByteCount);

        // One protocol stream may arrive through several writes, while two
        // protocol packets may arrive through one write. RX must conserve the
        // original binary stream regardless of native completion boundaries.
        byte[] responsePartOne = [0xA5, 0x00];
        byte[] responsePartTwo = [0xFF, 0x10, 0x20];
        byte[] mergedPackets = [0xAA, 0x55, 0x00, 0x01, 0xAA, 0x55, 0xFF, 0x02];
        var response = responsePartOne.Concat(responsePartTwo).Concat(mergedPackets).ToArray();
        await second.SendBytesAsync(responsePartOne, "", cancellation.Token);
        await Task.Delay(15, cancellation.Token);
        await second.SendBytesAsync(responsePartTwo, "", cancellation.Token);
        await second.SendBytesAsync(mergedPackets, "", cancellation.Token);
        Assert.Equal(response, await ReadBytesAsync(first, response.Length, cancellation.Token));
        await first.SendBytesAsync(request, "", cancellation.Token);
        Assert.Equal(request, await ReadBytesAsync(second, request.Length, cancellation.Token));
        Assert.Equal(0, first.SerialFrameErrorCount + first.SerialParityErrorCount + first.SerialOverrunErrorCount + first.SerialRxOverErrorCount);
        Assert.Equal(0, second.SerialFrameErrorCount + second.SerialParityErrorCount + second.SerialOverrunErrorCount + second.SerialRxOverErrorCount);

        // Leave both emulator settings at their original speed before closing.
        Assert.Equal(115200, await first.ChangeBaudRateAsync(115200, cancellation.Token));
        Assert.Equal(115200, await second.ChangeBaudRateAsync(115200, cancellation.Token));
    }

    [Com0comPair0Fact]
    public async Task LostNativeHandleReachesTheFaultIndicatorAndARealReopenClearsIt()
    {
        VerifyEmulatorEndpoint("CNCA0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        var model = ConnectionFaultIndicatorTests.ObserveSerialStatus(serial, bridge);
        await serial.ConnectAsync(new() { PortName = "CNCA0" }, new(), timeout.Token);
        await Task.Delay(600, timeout.Token); // Quiet native RX must remain healthy.
        Assert.True(serial.IsConnected);
        Assert.False(model.IsSerialConnectionFaulted);

        // Close only this test's registry-verified virtual handle. No physical
        // device, device-manager setting, or another application's port is touched.
        await Task.Run(GetOpenPort(serial).Close, timeout.Token);
        while (serial.ConnectionState != SerialConnectionState.Faulted || !model.IsSerialConnectionFaulted)
            await Task.Delay(20, timeout.Token);
        Assert.Contains("Serial receive failed", serial.LastError);
        Assert.Equal(1, serial.ConnectionErrorCount);

        await serial.DisconnectAsync(timeout.Token);
        Assert.True(model.IsSerialConnectionFaulted);
        await serial.ConnectAsync(new() { PortName = "CNCA0" }, new(), timeout.Token);
        Assert.True(serial.IsConnected);
        Assert.False(model.IsSerialConnectionFaulted);
        await serial.DisconnectAsync(timeout.Token);
        Assert.False(model.IsSerialConnectionFaulted);
    }

    [Com0comPair0Fact]
    public async Task RepeatedNativeMonitorLossDuringBinaryRxDisconnectsAndReopensPromptly()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var receiver = new SerialService();
        await using var peer = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), deadline.Token);
        var payload = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        var maxDisconnectMs = 0d;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await receiver.ConnectAsync(new() { PortName = "CNCA0" },
                new() { UseNativeIdleTimeout = attempt % 2 == 0, IdleTimeoutMs = 15 }, deadline.Token);
            var generation = receiver.ReceiveSessionGeneration;
            // Interrupting a previous in-flight peer write may have left its
            // outcome unknown. Start a new, explicit test session in that case.
            if (peer.IsTxHeld)
            {
                await peer.DisconnectAsync(deadline.Token);
                await peer.ConnectAsync(new() { PortName = "CNCB0" }, new(), deadline.Token);
                Assert.False(peer.IsTxHeld);
            }
            var before = receiver.ReceivedByteCount;
            using var producing = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var writes = Task.Run(async () =>
            {
                while (true)
                {
                    producing.Token.ThrowIfCancellationRequested();
                    await peer.SendBytesAsync(payload, "", producing.Token);
                    await Task.Delay(1, producing.Token);
                }
            });
            try
            {
                await WaitUntilAsync(() => receiver.ReceivedByteCount > before || writes.IsCompleted, deadline.Token);
                if (writes.IsCompleted) await writes;
                await Task.Run(GetOpenPort(receiver).Close, deadline.Token).WaitAsync(TimeSpan.FromSeconds(3));
                await WaitUntilAsync(() => receiver.ConnectionState == SerialConnectionState.Faulted, deadline.Token);
                var timer = Stopwatch.StartNew();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await receiver.DisconnectAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(3));
                maxDisconnectMs = Math.Max(maxDisconnectMs, timer.Elapsed.TotalMilliseconds);
                Assert.Equal(SerialConnectionState.Disconnected, receiver.ConnectionState);
                Assert.Equal(generation, receiver.ReceiveSessionGeneration);
            }
            finally
            {
                producing.Cancel();
                var error = await Record.ExceptionAsync(() => writes.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.True(error is OperationCanceledException or InvalidOperationException, error?.ToString());
            }
        }
        // Closing the receiver mid-write leaves bytes queued on the other end
        // of the emulator. Retire that backlog before releasing the shared pair.
        await peer.DisconnectAsync(deadline.Token);
        await using (var drain = new SerialService())
        {
            await drain.ConnectAsync(new() { PortName = "CNCA0" }, new(), deadline.Token);
            await DrainUntilQuietAsync(drain, deadline.Token);
            output.WriteLine($"Drained {drain.ReceivedByteCount} trailing bytes from com0com.");
        }
        await using var next = new SerialService();
        await next.ConnectAsync(new() { PortName = "CNCA0" }, new(), deadline.Token);
        await AssertNoRxAsync(next, deadline.Token);
        output.WriteLine($"20 native RX fault/reopen cycles; maximum disconnect {maxDisconnectMs:F2} ms.");
    }

    [Com0comPair0Fact]
    public async Task NativeMonitorLossDuringBlockedHardwareTxStopsTheWriteAndDisposesPromptly()
    {
        VerifyEmulatorEndpoint("CNCA0");
        VerifyEmulatorEndpoint("CNCB0");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var peer = new SerialService();
        await peer.ConnectAsync(new() { PortName = "CNCB0", RtsEnable = false }, new(), deadline.Token);
        var maxDisposeMs = 0d;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var sender = new SerialService();
            Task? writing = null;
            try
            {
                await sender.ConnectAsync(new() { PortName = "CNCA0", Handshake = SerialHandshakeMode.Rts }, new(), deadline.Token);
                var port = GetOpenPort(sender);
                await WaitUntilAsync(() => !port.CreateControlLinePort().ReadInputs().Cts, deadline.Token);
                var payload = new byte[128 * 1024];
                writing = sender.SendBytesAsync(payload, "", deadline.Token);
                await WaitUntilAsync(() => port.PendingBytes > 0, deadline.Token);
                Assert.False(writing.IsCompleted);
                await Task.Run(port.Close, deadline.Token).WaitAsync(TimeSpan.FromSeconds(3));
                await Assert.ThrowsAsync<InvalidOperationException>(() => writing.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.Equal(SerialConnectionState.Faulted, sender.ConnectionState);
                var timer = Stopwatch.StartNew();
                await sender.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                maxDisposeMs = Math.Max(maxDisposeMs, timer.Elapsed.TotalMilliseconds);
            }
            finally
            {
                if (writing is not null) await Record.ExceptionAsync(() => writing);
                await sender.DisposeAsync();
            }
        }
        output.WriteLine($"10 native faults during CTS-blocked TX; maximum dispose {maxDisposeMs:F2} ms.");
    }

    private static void VerifyEmulatorEndpoint(string name)
    {
        using var endpoint = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\com0com\port\" + name);
        Assert.NotNull(endpoint);
        Assert.Equal("com0com", endpoint.GetValue("Service"));
        using var parameters = endpoint.OpenSubKey("Device Parameters");
        Assert.Equal(name, parameters?.GetValue("PortName"));
    }

    private static bool UsesDtrHandshake(SerialHandshakeMode mode) =>
        mode is SerialHandshakeMode.Dtr or SerialHandshakeMode.DtrXOn or SerialHandshakeMode.DtrRts or SerialHandshakeMode.DtrRtsXOn;

    private static bool UsesRtsHandshake(SerialHandshakeMode mode) =>
        mode is SerialHandshakeMode.Rts or SerialHandshakeMode.RtsXOn or SerialHandshakeMode.DtrRts or SerialHandshakeMode.DtrRtsXOn;

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition()) await Task.Delay(10, cancellationToken);
    }

    private static async Task AssertNoRxAsync(SerialService service, CancellationToken cancellationToken)
    {
        using var quietWindow = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quietWindow.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await service.ReceivedBytes.ReadAsync(quietWindow.Token));
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task DrainUntilQuietAsync(SerialService service, CancellationToken cancellationToken)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            while (true)
            {
                quiet.CancelAfter(200);
                await service.ReceivedBytes.ReadAsync(quiet.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    private static Win32SerialTransport GetOpenPort(SerialService service)
    {
        var session = typeof(SerialService).GetField("_currentReceiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        return Assert.IsType<Win32SerialTransport>(session.GetType().GetProperty("Port")!.GetValue(session));
    }

    private static async Task<byte[]> ReadBytesAsync(SerialService service, int length, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        while (bytes.Count < length)
        {
            using var chunk = await service.ReceivedBytes.ReadAsync(cancellationToken);
            bytes.AddRange(chunk.Memory.Span);
        }
        Assert.Equal(length, bytes.Count);
        return bytes.ToArray();
    }
}

public sealed class Com0comPair0FactAttribute : FactAttribute
{
    public Com0comPair0FactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_COM0COM_PAIR0") != "1")
            Skip = "Set SERIAL_MONITOR_TEST_COM0COM_PAIR0=1 to test the explicit CNCA0/CNCB0 com0com emulator pair.";
    }
}

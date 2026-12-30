using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialSessionBoundaryTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void OnlyAnInlineWriteWithoutFlowControlCanAdmitRxInsideTheNativeCall(
        bool inline, bool noFlowControl, bool eligible)
    {
        using var signal = new ManualResetEvent(false);
        var clock = new Win32SerialIo.WriteClock();
        clock.BeginPart();
        var early = clock.BeginRead(signal);
        if (inline) clock.CompletedInline();
        var boundary = clock.Confirm(noFlowControl);
        Assert.Equal(eligible, early > boundary);
        Assert.True(early <= clock.ConfirmedAt);
    }

    [Fact]
    public void OnlyTheFinalPartCanSupplyTheCompletionSignal()
    {
        using var signal = new ManualResetEvent(false);
        var clock = new Win32SerialIo.WriteClock();
        clock.BeginPart();
        signal.Set();
        var previousPart = clock.BeginRead(signal);
        clock.CompletedInline();
        signal.Reset();
        clock.BeginPart();
        var duringStall = clock.BeginRead(signal);
        signal.Set();
        var valid = clock.BeginRead(signal);
        var boundary = clock.Confirm(noFlowControl: false);
        Assert.True(previousPart <= boundary && duringStall <= boundary && valid > boundary);
    }

    [Pair1Fact]
    public async Task CancelLifetimeAndImmediatelyReopenTheSamePort()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var serial = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5" }, new(), token);
        var settings = new SerialSettings { PortName = "COM4" };
        for (var i = 0; i < 5; i++)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            await serial.ConnectAsync(settings, new(), lifetime.Token);
            var previous = serial.ReceiveSessionGeneration;
            var oldReader = serial.ReceivedBytes;
            lifetime.Cancel();
            Assert.False(serial.IsConnected);
            await serial.ConnectAsync(settings, new(), token);
            await oldReader.Completion.WaitAsync(token);
            Assert.True(serial.ReceiveSessionGeneration > previous);
            await serial.SendBytesAsync([(byte)i], "", token);
            Assert.Equal(new byte[] { (byte)i }, await ReadAsync(peer, 1, token));
            await peer.SendBytesAsync([0x99], "", token);
            Assert.Equal(new byte[] { 0x99 }, await ReadAsync(serial, 1, token));
            await serial.DisconnectAsync(token);
        }
        Assert.Equal(0, serial.ConnectionErrorCount);
    }

    [Pair1Fact]
    public async Task FastReplyBeforeWriterResumesIsAcceptedButDataDuringCtsStallIsExcluded()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5", RtsEnable = true }, new(), token);
        await master.ConnectAsync(new() { PortName = "COM4", Handshake = SerialHandshakeMode.Rts }, new(), token);
        master.SetTransmitMode(SerialTransmitMode.DirectTest);
        await using var monitor = new ModbusRtuMonitorService(master);
        var port = GetPort(master);
        var field = typeof(Win32SerialTransport).GetField("_writePart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = (Func<ReadOnlyMemory<byte>, CancellationToken, int>)field.GetValue(port)!;
        var settings = new ModbusMonitorSettings { Quantity = 1, TimeoutMs = 3000 };
        var request = Convert.FromHexString("010300000001840A");
        var reply = Convert.FromHexString("010302002A399B");
        // The first round leaves the event signaled. Its signal must not
        // admit a reply while the new request is waiting for CTS.
        foreach (bool stalled in new[] { false, true })
        {
            if (stalled)
            {
                await peer.SetControlLineAsync(SerialControlLine.Rts, false, peer.ReceiveSessionGeneration, token);
                while (port.CreateControlLinePort().ReadInputs().Cts) await Task.Delay(5, token);
            }
            using var resume = new ManualResetEventSlim();
            field.SetValue(port, new Func<ReadOnlyMemory<byte>, CancellationToken, int>((bytes, ct) =>
            {
                int written = write(bytes, ct);
                resume.Wait(token);
                return written;
            }));
            var read = monitor.RunAsync(settings, false, token);
            try
            {
                if (stalled)
                {
                    while (port.PendingBytes == 0) await Task.Delay(5, token);
                    var stale = Convert.FromHexString("01030200017984");
                    await peer.SendBytesAsync(stale, "", token);
                    Assert.Equal(stale, await ReadAsync(master, stale.Length, token));
                    Assert.Equal(request.Length, peer.ReceivedByteCount);
                    await peer.SetControlLineAsync(SerialControlLine.Rts, true, peer.ReceiveSessionGeneration, token);
                }
                Assert.Equal(request, await ReadAsync(peer, request.Length, token));
                await peer.SendBytesAsync(reply, "", token);
                Assert.Equal(reply, await ReadAsync(master, reply.Length, token));
                Assert.False(read.IsCompleted);
            }
            finally { resume.Set(); }
            await read.WaitAsync(token);
            Assert.Equal(new ushort[] { 42 }, monitor.GetSnapshot().Values);
            Assert.True(master.IsConnected);
        }
    }

    [Pair1Fact]
    public async Task WriteAckAndReadbackCanFollowTheCompletionSignalWhileTheWriterIsPaused()
    {
        VerifyPair();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        await using var peer = new SerialService();
        await using var master = new SerialService();
        await peer.ConnectAsync(new() { PortName = "COM5" }, new(), token);
        await master.ConnectAsync(new() { PortName = "COM4" }, new(), token);
        master.SetTransmitMode(SerialTransmitMode.DirectTest);
        await using var monitor = new ModbusRtuMonitorService(master);
        var port = GetPort(master);
        var field = typeof(Win32SerialTransport).GetField("_writePart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var write = (Func<ReadOnlyMemory<byte>, CancellationToken, int>)field.GetValue(port)!;
        using var completed = new SemaphoreSlim(0);
        using var resume = new SemaphoreSlim(0);
        field.SetValue(port, new Func<ReadOnlyMemory<byte>, CancellationToken, int>((bytes, ct) =>
        {
            var count = write(bytes, ct);
            completed.Release();
            resume.Wait(token);
            return count;
        }));
        var operation = monitor.WriteAsync(new() { Quantity = 1, TimeoutMs = 3000 }, 0, new ushort[] { 42 }, token);
        try
        {
            foreach (var (request, response) in new[] { ("01060000002A0815", "01060000002A0815"),
                ("010300000001840A", "010302002A399B") })
            {
                await completed.WaitAsync(token);
                Assert.Equal(request, Convert.ToHexString(await ReadAsync(peer, 8, token)));
                var reply = Convert.FromHexString(response);
                await peer.SendBytesAsync(reply, "", token);
                Assert.Equal(reply, await ReadAsync(master, reply.Length, token));
                Assert.False(operation.IsCompleted);
                resume.Release();
            }
            await operation.WaitAsync(token);
            Assert.Equal(ModbusWriteState.Verified, monitor.GetSnapshot().WriteState);
        }
        finally
        {
            resume.Release(2);
            await monitor.StopAsync();
        }
    }

    private static Win32SerialTransport GetPort(SerialService serial)
    {
        var session = typeof(SerialService).GetField("_currentReceiveSession",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        return Assert.IsType<Win32SerialTransport>(session.GetType().GetProperty("Port")!.GetValue(session));
    }

    private static async Task<byte[]> ReadAsync(SerialService serial, int count, CancellationToken token)
    {
        var bytes = new List<byte>();
        while (bytes.Count < count)
        {
            using var chunk = await serial.ReceivedBytes.ReadAsync(token);
            bytes.AddRange(chunk.Memory.Span);
        }
        return bytes.ToArray();
    }

    private static void VerifyPair()
    {
        using var names = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        foreach (var (id, port, device) in new[] { ("CNCA1", "COM4", "11"), ("CNCB1", "COM5", "21") })
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\com0com\port\" + id);
            Assert.Equal("com0com", key?.GetValue("Service"));
            using var parameters = key?.OpenSubKey("Device Parameters");
            Assert.Equal(port, parameters?.GetValue("PortName"));
            Assert.Equal(port, names?.GetValue(@"\Device\com0com" + device));
        }
    }

    public sealed class Pair1FactAttribute : FactAttribute
    {
        public Pair1FactAttribute([CallerFilePath] string? path = null, [CallerLineNumber] int line = -1)
            : base(path, line)
        {
            if (Environment.GetEnvironmentVariable("SERIAL_MONITOR_TEST_COM0COM_PAIR1") != "1")
                Skip = "Opt in with SERIAL_MONITOR_TEST_COM0COM_PAIR1=1 for the verified COM4/COM5 emulator pair.";
        }
    }
}

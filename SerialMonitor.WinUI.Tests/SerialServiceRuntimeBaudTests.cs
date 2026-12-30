using System.Reflection;
using System.Text;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialServiceRuntimeBaudTests
{
    [Fact]
    public void CancellationAfterAWriteStartsStillAllowsVerifiedRollback()
    {
        using var cancellation = new CancellationTokenSource();
        var guard = new SerialChangeGuard(cancellation.Token, default, default, TimeSpan.FromSeconds(2));
        var baud = 115200;
        var writes = new List<int>();
        var failure = Assert.Throws<SerialBaudRateUpdateException>(() =>
            SerialBaudRateUpdate.Apply(57600, () => baud, requested =>
            {
                guard.BeginWrite();
                writes.Add(requested);
                baud = requested;
                if (requested == 57600)
                {
                    cancellation.Cancel();
                    throw new IOException("Driver rejected a partially applied change.");
                }
            }, guard));
        Assert.True(failure.StateRestored);
        Assert.Equal([57600, 115200], writes);
        Assert.Equal(115200, baud);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledInitialReadCannotStartABaudWriteAfterTheCallerLeaves(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        var session = typeof(SerialService).GetField("_currentReceiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(serial)!;
        using var release = new ManualResetEventSlim();
        var port = new StalledPort(release, stallRead: true);
        session.GetType().GetProperty("Port")!.SetValue(session, port);
        using var change = CancellationTokenSource.CreateLinkedTokenSource(token);
        var updating = serial.ChangeBaudRateAsync(57600, change.Token);
        try
        {
            await port.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (cancel) change.Cancel();
            var failure = await Record.ExceptionAsync(() => updating).AsTask().WaitAsync(TimeSpan.FromSeconds(4), token);
            if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else Assert.IsType<TimeoutException>(failure);
        }
        finally { release.Set(); }
        await serial.DisconnectAsync(token).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.True(port.Closed);
        Assert.Equal(0, port.Writes);
        Assert.Equal(115200, port.BaudRate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledBaudChangeRejectsTxAndKeepsHandleUntilDriverReturns(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        await using var serial = new SerialService();
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        var session = typeof(SerialService).GetField("_currentReceiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(serial)!;
        using var release = new ManualResetEventSlim();
        var port = new StalledPort(release);
        session.GetType().GetProperty("Port")!.SetValue(session, port);
        using var change = CancellationTokenSource.CreateLinkedTokenSource(token);
        var updating = serial.ChangeBaudRateAsync(57600, change.Token);
        try
        {
            await port.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (cancel) change.Cancel();
            var failure = await Record.ExceptionAsync(() => updating).AsTask().WaitAsync(TimeSpan.FromSeconds(4), token);
            if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else Assert.IsType<TimeoutException>(failure);
            Assert.Equal(SerialConnectionState.Faulted, serial.ConnectionState);
            Assert.Equal(0, serial.AppliedBaudRate);
            await Assert.ThrowsAsync<InvalidOperationException>(() => serial.SendBytesAsync([1], "", token));
            var disconnect = serial.DisconnectAsync(token);
            Assert.False(disconnect.IsCompleted);
            Assert.False(port.Closed);
            release.Set();
            await disconnect.WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.True(port.Closed);
            Assert.Equal(0, serial.AppliedBaudRate);
        }
        finally
        {
            release.Set();
            await Record.ExceptionAsync(() => updating);
        }
    }

    private sealed class StalledPort(ManualResetEventSlim release, bool stallRead = false) : ISerialTransport
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool Closed;
        public int BaudRate { get; private set; } = 115200;
        public int BytesToWrite => 0;
        internal int Writes;
        public int ReadOpenPortBaudRate()
        {
            if (stallRead) Stall();
            return BaudRate;
        }
        public void WriteOpenPortBaudRate(int value)
        {
            Writes++;
            if (!stallRead) Stall();
            BaudRate = value;
        }
        private void Stall()
        {
            Entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Driver test was not released.");
        }

        public void Close() => Closed = true;
        public void Dispose() { }
        public event Action<ISerialTransport, SerialLineError>? LineError { add { } remove { } }
        public long LastWriteCompletedTimestamp => 0;
        public void Open() => throw new NotSupportedException();
        public ISerialControlLinePort CreateControlLinePort() => throw new NotSupportedException();
        public NativeReadCompletion ReadNativeCompletion(CancellationToken token) => throw new NotSupportedException();
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) => throw new NotSupportedException();
        public ValueTask WriteSessionAsync(ReadOnlyMemory<byte> buffer, CancellationToken token, SerialWriteSources sources)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task MockRuntimeBaudChangeKeepsSameSessionChannelAndTxCounters()
    {
        await using var serial = new SerialService();
        await serial.ConnectAsync(new SerialSettings { PortName = "MOCK", BaudRate = 115200 }, new(), default);
        var generation = serial.ReceiveSessionGeneration;
        var channel = serial.ReceivedBytes;
        await serial.SendBytesAsync([0x01, 0x02], "before change", default);
        var written = serial.WrittenByteCount;
        Assert.Equal(115200, serial.AppliedBaudRate);

        var applied = await serial.ChangeBaudRateAsync(250000, default);

        Assert.Equal(250000, applied);
        Assert.Equal(250000, serial.AppliedBaudRate);
        Assert.True(serial.IsConnected);
        Assert.Equal(generation, serial.ReceiveSessionGeneration);
        Assert.Same(channel, serial.ReceivedBytes);
        Assert.Equal(written, serial.WrittenByteCount);
        await serial.SendBytesAsync([0x03, 0x04], "after change", default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        string received;
        do { received = Encoding.UTF8.GetString((await channel.ReadAsync(timeout.Token)).Bytes); }
        while (received != "after change" + Environment.NewLine);
        Assert.Equal(written + 2, serial.WrittenByteCount);
        Assert.Equal("after change" + Environment.NewLine, received);
    }

    [Fact]
    public async Task CancellationWhileWaitingForExistingWriteLeavesBaudAndSessionUntouched()
    {
        await using var serial = new SerialService();
        await serial.ConnectAsync(new SerialSettings { PortName = "MOCK", BaudRate = 115200 }, new(), default);
        var generation = serial.ReceiveSessionGeneration;
        var writeGate = (SemaphoreSlim)typeof(SerialService).GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        await writeGate.WaitAsync();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var configuring = serial.ChangeBaudRateAsync(57600, cancellation.Token);
            Assert.False(configuring.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => configuring.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(115200, serial.AppliedBaudRate);
            Assert.Equal(generation, serial.ReceiveSessionGeneration);
            Assert.True(serial.IsConnected);
        }
        finally { writeGate.Release(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000_001)]
    public async Task InvalidBaudLeavesCurrentConnectionUntouched(int invalidBaud)
    {
        await using var serial = new SerialService();
        await serial.ConnectAsync(new SerialSettings { PortName = "MOCK", BaudRate = 115200 }, new(), default);
        var generation = serial.ReceiveSessionGeneration;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => serial.ChangeBaudRateAsync(invalidBaud, default));
        Assert.Equal(115200, serial.AppliedBaudRate);
        Assert.Equal(generation, serial.ReceiveSessionGeneration);
        Assert.True(serial.IsConnected);
    }
}

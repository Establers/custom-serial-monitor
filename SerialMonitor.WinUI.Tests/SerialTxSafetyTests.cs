using System.Diagnostics;
using System.Reflection;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialTxSafetyTests
{
    [Fact]
    public async Task ThrowingSubscribersCannotTurnACompletedWriteIntoAnErrorOrBlockCleanup()
    {
        var token = TestContext.Current.CancellationToken;
        await using var service = new SerialService();
        int status = 0, errors = 0;
        service.StatusChanged += (_, _) => throw new IOException("Injected status observer error.");
        service.StatusChanged += (_, _) => Interlocked.Increment(ref status);
        service.Error += (_, _) => throw new IOException("Injected error observer error.");
        service.Error += (_, _) => Interlocked.Increment(ref errors);
        await service.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        await service.SendTerminalInputAsync([65], service.ReceiveSessionGeneration, token);
        Assert.Equal(1, service.WrittenByteCount);
        Assert.True(service.IsConnected);
        Assert.Null(service.LastError);
        Assert.True(status > 0);
        await service.DisconnectAsync(token);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConnectAsync(new() { PortName = "invalid/path" }, new(), token));
        Assert.Contains("Failed to open", ex.Message);
        Assert.Equal(1, errors);
        Assert.Equal(SerialConnectionState.Faulted, service.ConnectionState);
        await service.DisconnectAsync(token);
        Assert.Equal(SerialConnectionState.Disconnected, service.ConnectionState);
    }

    [Fact]
    public async Task MockEchoPreservesBridgeSpacingExclusiveHexAndTerminalStream()
    {
        var token = TestContext.Current.CancellationToken;
        await using var service = new SerialService();
        await service.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        var echoes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        service.CaptureBytesReceived += (_, chunk) =>
        {
            var text = System.Text.Encoding.UTF8.GetString(chunk.Bytes);
            if (text.StartsWith("01", StringComparison.Ordinal) || text == "한") echoes.Enqueue(text);
        };
        await service.SendBridgeBytesAsync([1, 255], token);
        await using (var lease = service.AcquireExclusiveSession("wire"))
            await lease.SendAsync([1, 255], token);
        await service.SendTerminalInputAsync(System.Text.Encoding.UTF8.GetBytes("한"), service.ReceiveSessionGeneration, token);
        Assert.Equal(new[] { "01 FF" + Environment.NewLine, "01FF", "한" }, echoes.ToArray());
    }

    [Fact]
    public void RetiredWritesCannotAlterTheNextSessionOrEraseItsError()
    {
        var ledger = new SerialTxLedger();
        ledger.Connected(7);
        ledger.Record(7, new(8, new SerialWriteTimeoutException(3, 8)));
        Assert.True(ledger.Held);
        Assert.Equal(3, ledger.Written);
        ledger.Connected(8);
        var current = new SerialQueueFullException();
        ledger.Record(8, new(9, current));
        ledger.Record(7, new(8, null));
        ledger.Record(7, new(8, new SerialWriteInterruptedException(4, 8, true, new IOException())));
        Assert.Equal(3, ledger.Written);
        Assert.False(ledger.Held);
        Assert.Same(current, ledger.Issue);
        ledger.Record(8, new(4, null));
        Assert.Equal(7, ledger.Written);
        Assert.Null(ledger.Issue);
        Assert.False(ledger.TakeRecovery(7));
        Assert.True(ledger.TakeRecovery(8));
    }

    [Fact]
    public async Task TransientTxRecoveryCannotClearAnUnrelatedWarning()
    {
        await using var service = new SerialService();
        var token = TestContext.Current.CancellationToken;
        await service.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var ledger = (SerialTxLedger)typeof(SerialService).GetField("_tx", fields)!.GetValue(service)!;
        ledger.Record(service.ReceiveSessionGeneration, new(10, new SerialQueueFullException()));
        typeof(SerialService).GetMethod("ReportError", fields)!.Invoke(service, ["Port scan warning", false, null]);
        await service.SendBytesAsync([1], "", token);
        Assert.Equal("Port scan warning", service.LastError);
        Assert.Null(ledger.Issue);
    }

    [Fact]
    public async Task HoldDisarmsAutomaticReconnectAndSequenceResume()
    {
        await using var service = new SerialService();
        await using var bridge = new SerialBridgeService();
        var token = TestContext.Current.CancellationToken;
        var model = ConnectionFaultIndicatorTests.ObserveSerialStatus(service, bridge);
        await service.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var armed = typeof(MainViewModel).GetField("_autoReconnectArmed", flags)!;
        armed.SetValue(model, 1);
        var ledger = (SerialTxLedger)typeof(SerialService).GetField("_tx", flags)!.GetValue(service)!;
        ledger.Record(service.ReceiveSessionGeneration, new(8, new SerialWriteTimeoutException(3, 8)));
        typeof(SerialService).GetMethod("RaiseStatusChanged", flags)!.Invoke(service, null);
        Assert.Equal(0, armed.GetValue(model));
        Assert.False(model.CanSendManualTx);
        Assert.False((bool)typeof(MainViewModel).GetMethod("CanWaitForSequenceReconnect", flags)!.Invoke(model, null)!);
        Assert.False((bool)typeof(MainViewModel).GetMethod("CanRunCommandSequence", flags)!.Invoke(model, [null])!);
        Assert.Equal(3, service.WrittenByteCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledReopenPreservesTheIssueAndBlocksAutomaticReconnectUntilManualSuccess(bool uncertain)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var serial = new SerialService();
        var settings = new SerialSettings { PortName = "MOCK" };
        await serial.ConnectAsync(settings, new(), token);
        var ledger = (SerialTxLedger)typeof(SerialService).GetField("_tx",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        var oldGeneration = serial.ReceiveSessionGeneration;
        Exception issue = uncertain
            ? new SerialWriteInterruptedException(0, 10, true, new IOException())
            : new SerialWriteTimeoutException(3, 10);
        ledger.Record(oldGeneration, new(10, issue));
        await serial.DisconnectAsync(token);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool prematurelyUnblocked = false;
        void CancelOnConnect(object? _, EventArgs args)
        {
            if (!serial.IsConnected) return;
            prematurelyUnblocked |= !serial.IsTxHeld;
            cancel.Cancel();
        }
        serial.StatusChanged += CancelOnConnect;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serial.ConnectAsync(settings, new(), cancel.Token));
        serial.StatusChanged -= CancelOnConnect;
        Assert.False(prematurelyUnblocked);
        Assert.True(serial.IsTxHeld);
        Assert.Same(issue, ledger.Issue);
        Assert.Equal(SerialConnectionState.Disconnected, serial.ConnectionState);
        await Assert.ThrowsAsync<SerialTxBlockedException>(() => serial.ReconnectAsync(settings, new(), token));

        await serial.ConnectAsync(settings, new(), token);
        Assert.False(serial.IsTxHeld);
        Assert.Null(ledger.Issue);
        ledger.Record(oldGeneration, new(10, issue));
        await serial.SendBytesAsync([42], "OK", token);
        Assert.Equal(uncertain ? 1L : 4L, serial.WrittenByteCount);
    }

    [Fact]
    public async Task SuccessfulStartupCannotClearAnIssueReportedByTheNewSession()
    {
        await using var serial = new SerialService();
        var ledger = (SerialTxLedger)typeof(SerialService).GetField("_tx",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(serial)!;
        var issue = new SerialWriteTimeoutException(2, 4);
        serial.StatusChanged += (_, _) =>
        {
            if (serial.IsConnected) ledger.Record(serial.ReceiveSessionGeneration, new(4, issue));
        };
        var token = TestContext.Current.CancellationToken;
        await serial.ConnectAsync(new() { PortName = "MOCK" }, new(), token);
        Assert.True(serial.IsTxHeld);
        Assert.Same(issue, ledger.Issue);
        Assert.Equal(2, serial.WrittenByteCount);
        await Assert.ThrowsAsync<SerialTxBlockedException>(() => serial.SendBytesAsync([1], "TX", token));
    }

    [Fact]
    public void FirstReadIsAssociatedBeforeConsumptionAndGapsUseTheSamePair()
    {
        var timing = new SerialRxTiming();
        timing.ObserveDriverQueue(8, 16384);
        timing.ObserveDriverQueue(1024, 16384);
        timing.ObserveDriverQueue(4, 16384);
        Assert.Equal((1024u, 16384u), timing.DriverQueue);
        timing.MarkTxStart(10);
        long first = timing.CaptureTxStart(15);
        timing.MarkTxStart(20);
        long second = timing.CaptureTxStart(40);
        timing.Observe(15, 50, 0, 2, first);
        Assert.Equal(5, timing.Snapshot().FirstDelay);
        timing.Observe(40, 100, 2, 4, second);
        Assert.Equal(20, timing.Snapshot().FirstDelay);
        Assert.Equal(0, timing.Snapshot().Max.Ticks);
        timing.Observe(60, 110, 6, 1, 0);
        timing.Observe(70, 160, 7, 3, 0);
        timing.Observe(700, 800, 99, 3, 0); // bridge dropped a range
        var sample = timing.Snapshot();
        Assert.Equal(new SerialDeliveryGap(50, 10, 50, 90, 7, 3), sample.Max);
        Assert.Equal(new long[] { 35, 50, 60, 90, 100 }, sample.Delays);
        for (int i = 0; i < 2048; i++) timing.Observe(1000 + i, 1001 + i, 102 + i, 1, 0);
        Assert.Equal(512, timing.Snapshot().Delays.Length);
        Assert.All(timing.Snapshot().Delays, value => Assert.Equal(1, value));
    }

    [Fact]
    public void KnownFailureAfterFirstPartPreservesConfirmedBytesAndFaultReason()
    {
        int calls = 0;
        var cause = new IOException("unplugged");
        var error = Assert.Throws<SerialWriteInterruptedException>(() =>
            Win32SerialTransport.WriteInParts(new byte[10], 4, (_, _) => ++calls == 1 ? 4 : throw cause, TestContext.Current.CancellationToken));
        Assert.Equal(2, calls);
        Assert.Same(cause, error.InnerException);
        Assert.Equal(4, error.Written);
        Assert.True(new SerialWriteResult(10, error).MustHold);
        Assert.Equal(4, new SerialWriteResult(10, new InvalidOperationException("TX", error)).Confirmed);
    }

    [Fact]
    public void RoutineStatusUpdatesUseElapsedTimeNotChunkCount()
    {
        var gate = new TrafficNotifications();
        int published = 0;
        for (int i = 0; i < 10_000; i++)
            if (gate.TryNotify(i * Stopwatch.Frequency / 10_000)) published++;
        Assert.Equal(4, published);
        Assert.True(gate.TryNotify(Stopwatch.Frequency));
    }
}

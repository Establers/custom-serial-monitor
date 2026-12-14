using System.Text.Json;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ProtocolInsightsTests
{
    private static readonly byte[] Request = Convert.FromHexString("010300000002C40B");
    private static readonly byte[] Reply = Convert.FromHexString("01030400E60029DA1A");

    [Fact]
    public async Task HiddenAnalysisRetainsLinksAndCountsButExcludesAmbiguousAndExceptionalTiming()
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = new ProtocolViewModel(analyzer) { SelectedViewIndex = 1 };
        var now = DateTimeOffset.Now;
        void Observe(byte[] frame, int ms) =>
            Assert.True(analyzer.TryEnqueue(frame, ProtocolDirection.Rx, 1, now.AddMilliseconds(ms),
                new ProtocolInputTiming(0, true, 40, 1.75)));
        Observe(Request, 0);
        Observe(Reply, 17);
        Observe([.. Request, .. Reply], 30);
        Observe(Request, 40);
        Observe(Reply, 40);
        Observe(Request, 50);
        Observe(Convert.FromHexString("018302C0F1"), 60);
        var bad = Request.ToArray();
        bad[^1] ^= 1;
        Observe(bad, 70);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (analyzer.Snapshot(includeFrames: false).TotalFrames < 9) await Task.Delay(10, timeout.Token);
        Assert.Empty(model.Frames);
        model.IsVisible = true;
        model.SelectedFrame = model.Frames[0];
        var request = model.Inspect()!;
        Assert.Equal(4, request.Occurrences);
        Assert.Equal(2, request.Peer!.Id);
        Assert.Equal(new ResponseTimes(1, 17, 17, 17, 17), request.Timing);
        model.ToggleReference();
        model.SelectedFrame = model.Frames[1];
        var reply = model.Inspect()!;
        Assert.Equal(1, reply.Peer!.Id);
        Assert.Equal(3, reply.Occurrences);
        Assert.Contains(Reply.Length - 1, reply.Differences);
        Assert.DoesNotContain(0, reply.Differences);
        using var json = JsonDocument.Parse(reply.ExportJson());
        Assert.Equal(1, json.RootElement.GetProperty("LengthDelta").GetInt32());
        Assert.Equal(Reply, Convert.FromHexString(json.RootElement.GetProperty("Packet").GetProperty("Hex").GetString()!));
        model.FilterCrcErrors();
        Assert.Equal(ProtocolCrcStatus.Invalid, Assert.Single(model.Frames).Frame.CrcStatus);
        model.ResetStatistics();
        Assert.Equal(0, analyzer.GetResponseTimes().Count);
        model.Clear();
        Assert.Equal("Pin HEX", model.ReferenceLabel);
    }

    [Fact]
    public async Task TimingWindowAdvancesIndependentlyOfFrameEviction()
    {
        await using var analyzer = new ModbusRtuAnalyzer(historyCapacity: 2);
        analyzer.SetEnabled(true);
        var time = DateTimeOffset.Now;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var boundary = new ProtocolInputTiming(0, true, 40, 1.75);
        for (var batch = 0; batch < 17; batch++)
        {
            for (var i = 0; i < 128; i++)
            {
                Assert.True(analyzer.TryEnqueue(Request, ProtocolDirection.Rx, 1, time, boundary));
                Assert.True(analyzer.TryEnqueue(Reply, ProtocolDirection.Rx, 1, time.AddMilliseconds(batch + 1), boundary));
                time = time.AddMilliseconds(50);
            }
            while (analyzer.Snapshot(includeFrames: false).PendingBytes != 0) await Task.Delay(1, timeout.Token);
        }
        var times = analyzer.GetResponseTimes();
        Assert.Equal(2048, times.Count);
        Assert.Equal(2, times.Minimum);
        Assert.Equal(17, times.Maximum);
        Assert.Equal(2, analyzer.Snapshot().RetainedCount);
    }

    [Fact]
    public void NearestRankPercentileExcludesInvalidDurations()
    {
        var times = ResponseTimes.Summarize(Enumerable.Range(1, 20).Select(i => (double)i)
            .Concat(new[] { 0, -1, double.NaN, double.PositiveInfinity }));
        Assert.Equal(new ResponseTimes(20, 1, 10.5, 20, 19), times);
    }

    [Fact]
    public void DeviceHistoryIsBoundedWithEngineeringLimitsAndLatchedTransientAlerts()
    {
        var data = new ModbusTelemetry();
        var settings = new ModbusMonitorSettings { Quantity = 1, Scale = 0.5, ValueType = ModbusValueType.Int16 };
        var channel = RegisterChannel.Create(settings, 0)!;
        void Read(ushort value) => data.Record(1, 1, 5, settings, [value]);
        for (ushort i = 0; i < 300; i++) Read(i);
        var history = data.History(channel);
        Assert.Equal(120, history.Length);
        Assert.Equal(90, history[0].Value);
        Assert.Equal(149.5, history[^1].Value);
        Assert.Equal(256, Assert.Single(data.Reports()).Times.Count);
        Assert.False(ModbusRtuViewModel.TryRange("2", "1", out _));
        Assert.False(ModbusRtuViewModel.TryRange("NaN", "", out _));
        Assert.True(ModbusRtuViewModel.TryRange("0", "5", out var range));
        Assert.True(data.SetRange(1, channel, range));
        Read(10);
        Assert.Empty(data.Alerts());
        Read(65535);
        Read(2);
        var alert = Assert.Single(data.Alerts());
        Assert.Equal(-0.5, alert.Sample.Value);
        Read(12);
        data.Acknowledge(1, alert);
        data.Acknowledge(1, Assert.Single(data.Alerts()));
        Assert.Empty(data.Alerts());
        data.Record(1, 2, null, null, null);
        data.Record(1, 2, null, null, null);
        Assert.Equal(2, data.Reports()[1].Consecutive);
        Assert.Equal(0, data.Reports()[1].Times.Count);
        data.Record(1, 2, 7, null, null);
        Assert.Equal(0, data.Reports()[1].Consecutive);
        Assert.Equal(2, data.Reports()[1].Failures);
        data.Record(2, 1, null, null, null);
        Assert.Empty(data.History(channel));
        Assert.Equal(default, data.Range(channel));
        Assert.Null(Assert.Single(data.Reports()).LastSuccess);
    }

    [Theory]
    [InlineData(0.1, 0.3)]
    [InlineData(-0.1, -0.3)]
    public void IntegerEngineeringLimitsIncludeTheDisplayedDecimalBoundary(double scale, double limit)
    {
        var settings = new ModbusMonitorSettings { Quantity = 1, Items = [new() { Address = 0, Scale = scale }] };
        var channel = RegisterChannel.Create(settings, 0)!;
        var data = new ModbusTelemetry();
        data.BindConnection(1);
        Assert.True(data.SetRange(1, channel, new(limit, limit)));
        data.Record(1, 1, 10, settings, [3]);
        Assert.Empty(data.Alerts());
        Assert.Equal(limit, Assert.Single(data.History(channel)).Value);
        data.Record(1, 1, 10, settings, [4]);
        Assert.Single(data.Alerts());
    }

    [Fact]
    public void LimitsIgnoreTheSecondWordOfANewMultiRegisterItem()
    {
        var settings = new ModbusMonitorSettings { Quantity = 4 };
        var channel = RegisterChannel.Create(settings, 1)!;
        var data = new ModbusTelemetry();
        data.BindConnection(1);
        Assert.True(data.SetRange(1, channel, new(0, 10)));
        settings.Items.Add(new() { Address = 0, ValueType = ModbusValueType.Int32 });
        settings.Validate();
        data.Record(1, 1, 10, settings, [0, 20, 0, 0]);
        Assert.Empty(data.Alerts());
        Assert.Null(RegisterChannel.Create(settings, 1));
        settings.Items.Clear();
        data.Record(1, 1, 10, settings, [0, 20, 0, 0]);
        Assert.Single(data.Alerts());
    }

    [Fact]
    public void SparseItemsRestartPairingForUnnamed32BitRows()
    {
        var settings = new ModbusMonitorSettings
        {
            Quantity = 6, ValueType = ModbusValueType.UInt32, Items = [new() { Address = 2 }]
        };
        settings.Validate();
        Assert.NotNull(RegisterChannel.Create(settings, 0));
        Assert.NotNull(RegisterChannel.Create(settings, 2));
        Assert.NotNull(RegisterChannel.Create(settings, 3));
        Assert.Null(RegisterChannel.Create(settings, 4));
        Assert.Null(RegisterChannel.Create(settings, 5));
    }

    [Fact]
    public void LongReadsAndNewRequestsCannotGrowHistoryUnbounded()
    {
        var data = new ModbusTelemetry();
        var settings = new ModbusMonitorSettings { Function = 1, Quantity = 2000 };
        var first = RegisterChannel.Create(settings, 0)!;
        for (var i = 0; i < 100; i++) data.Record(1, 1, 2, settings, new ushort[2000]);
        Assert.Equal(8, data.History(first).Length);
        for (var i = 1; i <= 64; i++)
        {
            settings.Address = i;
            data.Record(1, 1, 2, settings, new ushort[2000]);
        }
        Assert.Empty(data.History(first));
        var split = new ModbusMonitorSettings { ValueType = ModbusValueType.Float32, Items = [new() { Address = 1 }] };
        Assert.Null(RegisterChannel.Create(split, 0));
    }
}

public sealed partial class ModbusRtuMonitorServiceTests
{
    [Fact]
    public async Task ReconnectRejectsDelayedHistoryActionsBeforeTheNextRefreshOrExchange()
    {
        var (serial, device) = Device();
        await using var service = new ModbusRtuMonitorService(serial);
        var model = new ModbusRtuViewModel(service, () => true, () => Task.CompletedTask, () => { });
        var source = model.Telemetry!;
        var settings = new ModbusMonitorSettings { Quantity = 1 };
        var channel = RegisterChannel.Create(settings, 0)!;
        var original = source.ConnectionGeneration;
        Assert.True(source.SetRange(original, channel, new(0, 5)));
        source.Record(original, 1, 5, settings, [6]);
        var oldAlert = Assert.Single(source.Alerts());

        device.Disconnect();
        device.Reconnect();
        Assert.False(source.SetRange(original, channel, new(0, 5)));
        Assert.Empty(source.Alerts());
        Assert.Empty(source.History(channel));
        var current = source.ConnectionGeneration;
        Assert.Equal(device.Generation, current);
        source.Record(current, 1, 7, settings, [6]);
        Assert.Empty(source.Alerts());

        Assert.True(source.SetRange(current, channel, new(0, 8)));
        source.Record(current, 1, 8, settings, [9]);
        var alert = Assert.Single(source.Alerts());
        Assert.False(source.SetRange(original, channel, default));
        Assert.False(source.SetRange(original, channel, new(0, 5)));
        source.Acknowledge(original, alert);
        source.Acknowledge(current, oldAlert);
        source.Record(original, 1, 10, settings, [100]);
        source.Record(original, 1, null, null, null);
        source.BindConnection(original);
        Assert.Equal(current, source.ConnectionGeneration);
        Assert.Equal(new RegisterRange(0, 8), source.Range(channel));
        Assert.Same(alert, Assert.Single(source.Alerts()));
        Assert.Equal(new double[] { 6, 9 }, source.History(channel).Select(sample => sample.Value));
        var report = Assert.Single(source.Reports());
        Assert.Equal(2, report.Success);
        Assert.Equal(0, report.Failures);
        source.Acknowledge(current, alert);
        Assert.Empty(source.Alerts());
        Assert.True(source.SetRange(current, channel, default));
        Assert.Equal(default, source.Range(channel));
        Assert.Empty(device.Sent);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task HighAddressesMatchTheRequestTableAndHistory(byte function)
    {
        var (serial, device) = Device();
        device.OnSend = packet =>
        {
            device.Emit(ReadReply(packet, [232, 1, 2, 65535]));
            return Task.CompletedTask;
        };
        await using var service = new ModbusRtuMonitorService(serial);
        var model = new ModbusRtuViewModel(service, () => true, () => Task.CompletedTask, () => { });
        model.ApplySettings(new()
        {
            UnitId = 247, Function = function, Address = 65532, Quantity = 4,
            Items = [new() { Address = 65533, ValueType = ModbusValueType.UInt32 }]
        });
        await model.RunAsync(false);
        Assert.Equal(new byte[] { 247, function, 0xFF, 0xFC, 0, 4 }, Assert.Single(device.Sent)[..6]);
        Assert.Equal(new[] { "65532", "65533–65534", "65535" }, model.Rows.Select(row => row.AddressText));
        Assert.Equal(new[] { "00E8", "0001 0002", "FFFF" }, model.Rows.Select(row => row.RawText));
        Assert.Equal(new[] { "232", "65538", "65535" }, model.Rows.Select(row => row.ValueText));
        foreach (var row in model.Rows)
        {
            model.SelectedRow = row;
            var channel = model.SelectedChannel!;
            Assert.Equal(247, channel.Request.UnitId);
            Assert.Equal(function, channel.Request.Function);
            Assert.Equal(row.Address, channel.Address);
            Assert.Equal(row.Address.ToString(System.Globalization.CultureInfo.InvariantCulture), model.WriteAddressText);
            Assert.Equal(double.Parse(row.ValueText, System.Globalization.CultureInfo.InvariantCulture),
                Assert.Single(service.Telemetry.History(channel)).Value);
        }
    }

    [Fact]
    public async Task CompareOnlyWrittenAddressesAndKeepActualReadBackOnMismatch()
    {
        var (serial, device) = Device();
        device.OnSend = packet =>
        {
            device.Emit(packet[1] == 3 ? ReadReply(packet, [5, 6]) : WriteAck(packet));
            return Task.CompletedTask;
        };
        await using var service = new ModbusRtuMonitorService(serial);
        var token = TestContext.Current.CancellationToken;
        await service.RunAsync(Settings(), false, token);
        await Assert.ThrowsAsync<ModbusExchangeException>(() => service.WriteAsync(Settings(), 11, new ushort[] { 9 }, token));
        var comparison = service.GetSnapshot().Comparison!;
        Assert.Equal(11, comparison.Address);
        Assert.Equal((ushort)6, Assert.Single(comparison.Previous!));
        Assert.Equal((ushort)9, Assert.Single(comparison.Requested));
        Assert.Equal((ushort)6, Assert.Single(comparison.ReadBack));
        Assert.False(comparison.Verified);
        Assert.Equal(3, device.Sent.Count);
        Assert.Equal(3, Assert.Single(service.Telemetry.Reports()).Times.Count);
        Assert.Equal(2, service.Telemetry.History(RegisterChannel.Create(Settings(), 11)!).Length);
    }
}

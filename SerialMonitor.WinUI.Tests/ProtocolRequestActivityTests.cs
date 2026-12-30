using Microsoft.UI.Xaml;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ProtocolRequestActivityTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();

    private ProtocolViewModel Model(IProtocolAnalyzer analyzer) =>
        new(analyzer) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };

    private async Task Observe(IProtocolAnalyzer analyzer, byte[] frame, int age, bool tx = false)
    {
        var prior = analyzer.Snapshot(includeFrames: false).LastFrameId;
        Assert.True(analyzer.TryEnqueue(frame, tx ? ProtocolDirection.Tx : ProtocolDirection.Rx, 1,
            _clock.Now.AddMilliseconds(-age), new ProtocolInputTiming(0, true, 40, 1.75)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (analyzer.Snapshot(includeFrames: false).LastFrameId <= prior) await Task.Delay(5, timeout.Token);
    }

    [Fact]
    public async Task DrillDownIncludesOnlyMatchingPairsAndRestoresOrdinaryFilterAndSelection()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 2), 3000, true);
        await Observe(analyzer, Convert.FromHexString("018302C0F1"), 2990);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 20, 2), 2000, true);
        await Observe(analyzer, Convert.FromHexString("018302C0F1"), 1980);
        model.FilterDirectionIndex = 2;
        Assert.True(model.TryApplyFilters());
        model.SelectedFrame = model.Frames[0];
        model.ShowRequests(true);
        Assert.Equal(2, model.RequestRows.Count);
        Assert.Equal(Visibility.Collapsed, model.PacketListVisibility);
        var row = model.RequestRows[1];
        Assert.Equal("20–21", row.Address);
        Assert.Equal(1, row.Activity.Exceptions);
        Assert.Equal("—", row.Average);
        model.OpenRequest(row);
        Assert.Equal(new long[] { 3, 4 }, model.Frames.Select(f => f.Id));
        Assert.Equal(4, model.SelectedFrame!.Id);
        Assert.Equal(Visibility.Visible, model.RequestFilterVisibility);
        model.ClearRequestFilter();
        Assert.Equal(new long[] { 1, 3 }, model.Frames.Select(f => f.Id));
        Assert.Equal(1, model.SelectedFrame!.Id);
        Assert.False(model.IsFollowingLatest);
        Assert.Equal(Visibility.Collapsed, model.RequestFilterVisibility);
    }

    [Fact]
    public async Task TimeWindowAgesEvenWithoutNewFramesAndFreezesAcrossPauseAndHiddenTabs()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(7, 3, 0, 1), 2000);
        model.ShowRequests(true);
        var row = Assert.Single(model.RequestRows);
        _clock.Now = _clock.Now.AddSeconds(1);
        model.Refresh();
        Assert.Same(row, Assert.Single(model.RequestRows));
        Assert.Contains("3", row.RecentRequest);
        model.IsDisplayPaused = true;
        model.IsVisible = false;
        Assert.Empty(model.RequestRows);
        _clock.Now = _clock.Now.AddMinutes(2);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(8, 3, 0, 1), 1000);
        model.IsVisible = true;
        Assert.Equal("7", Assert.Single(model.RequestRows).Unit);
        Assert.Equal(1, model.PendingDisplayFrames);
        model.OpenRequest(model.RequestRows[0]);
        Assert.Equal(1, Assert.Single(model.Frames).Id);
        model.IsDisplayPaused = false;
        Assert.Empty(model.Frames);
        model.ShowRequests(true);
        Assert.Equal("8", Assert.Single(model.RequestRows).Unit);
        _clock.Now = _clock.Now.AddSeconds(60);
        model.Refresh();
        Assert.Empty(model.RequestRows);
        Assert.Equal(Visibility.Visible, model.RequestEmptyVisibility);
        model.Clear();
        model.ShowRequests(false);
        Assert.Equal(Visibility.Collapsed, model.RequestFilterVisibility);
    }

    [Fact]
    public async Task RequestViewIsLocalToPassiveModbusAndDoesNotPersistAcrossProtocolChanges()
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(9, 4, 39, 1), 1000);
        model.ShowRequests(true);
        model.OpenRequest(Assert.Single(model.RequestRows));
        model.SelectedViewIndex = 3;
        Assert.Equal(Visibility.Collapsed, model.RequestFilterVisibility);
        Assert.Equal(Visibility.Collapsed, model.RequestSwitchVisibility);
        model.ShowRequests(true);
        Assert.False(model.IsRequestSummary);
        model.SelectedViewIndex = 1;
        Assert.Empty(model.Frames);
        model.ShowRequests(true);
        model.SelectedViewIndex = 2;
        Assert.Equal(Visibility.Collapsed, model.RequestSummaryVisibility);
        Assert.Equal(Visibility.Collapsed, model.PacketListVisibility);
        model.SelectedViewIndex = 1;
        Assert.True(model.IsPacketList);
    }

    [Fact]
    public async Task DisablingAnalysisDoesNotLeaveAnInvisibleRequestFilterOnRetainedPackets()
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(2, 3, 0, 1), 500);
        model.ShowRequests(true);
        model.OpenRequest(model.RequestRows[0]);
        Assert.Single(model.Frames);
        model.SelectedPresentationIndex = 0;
        Assert.Equal(2, model.Frames.Count);
        Assert.False(analyzer.Enabled);
        Assert.Equal(Visibility.Collapsed, model.RequestFilterVisibility);
        Assert.Equal(Visibility.Collapsed, model.RequestSwitchVisibility);
    }

    [Fact]
    public async Task ContinuedRequestsWithAnOlderReplyAreDistinguishedFromAnIdleBus()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        var request = ModbusRtuRequestBuilder.Read(1, 3, 0, 2);
        await Observe(analyzer, request, 5100);
        await Observe(analyzer, Convert.FromHexString("018302C0F1"), 5090);
        await Observe(analyzer, request, 4100);
        await Observe(analyzer, request, 3100);
        model.ShowRequests(true);
        var row = Assert.Single(model.RequestRows);
        Assert.False(row.ReplyBehind);
        await Observe(analyzer, request, 2100);
        await Observe(analyzer, request, 1100);
        _clock.Now = _clock.Now.AddSeconds(1);
        model.Refresh();
        Assert.Same(row, Assert.Single(model.RequestRows));
        Assert.True(row.ReplyBehind);
        model.OpenRequest(row);
        model.ClearRequestFilter();
        Assert.Null(model.SelectedFrame);
        Assert.DoesNotContain("CRC", model.Details);
        Assert.True(model.IsFollowingLatest);
    }

    [Fact]
    public async Task AssignmentChangesRefreshLabelsWithoutTraffic()
    {
        var library = new ModbusDeviceLibrary(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            Path.Combine(AppContext.BaseDirectory, "docs", "modbus_sensor_ee071.json"));
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer, library) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(9, 4, 39, 1), 500);
        model.ShowRequests(true);
        var generic = Assert.Single(model.RequestRows).Description;
        model.AssignMonitorProduct(9, Assert.Single((await model.LoadMonitorCatalogAsync()).Items));
        Assert.Contains("온도 (정수)", Assert.Single(model.RequestRows).Description);
        model.RemoveMonitorProduct(9);
        Assert.Equal(generic, Assert.Single(model.RequestRows).Description);
    }
}

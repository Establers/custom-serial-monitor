using Microsoft.UI.Xaml;
using System.Reflection;
using System.Runtime.CompilerServices;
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
    public async Task PauseKeepsTheVisibleCutoffWhenALiveRequestIsAboutToExpire()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 59900);
        model.ShowRequests(true);
        var row = Assert.Single(model.RequestRows);
        _clock.Now = _clock.Now.AddMilliseconds(250);
        model.Refresh();
        Assert.Same(row, Assert.Single(model.RequestRows));
        model.IsDisplayPaused = true;
        model.OpenRequest(Assert.Single(model.RequestRows));
        Assert.Equal(1, Assert.Single(model.Frames).Id);
        model.IsDisplayPaused = false;
        Assert.Empty(model.Frames);
    }

    [Fact]
    public async Task RestartDoesNotPresentLastRunsRequestsAsNewTrafficBeforeFirstNewFrame()
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 2000);
        model.ShowRequests(true);
        Assert.Single(model.RequestRows);
        model.SelectedPresentationIndex = 0;
        model.SelectedPresentationIndex = 1;
        Assert.Single(model.Frames);
        model.ShowRequests(true);
        Assert.Empty(model.RequestRows);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(2, 3, 0, 1), 1000);
        model.Refresh(force: true);
        Assert.Equal("2", Assert.Single(model.RequestRows).Unit);
    }

    [Fact]
    public async Task ReconnectBeforeFirstReplyDoesNotShowLastDevicesActivity()
    {
        var serial = DispatchProxy.Create<ISerialService, ModbusMonitorBoundaryTests.BoundarySerial>();
        var port = (ModbusMonitorBoundaryTests.BoundarySerial)(object)serial;
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        var main = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainViewModel).GetField("_serialService", flags)!.SetValue(main, serial);
        typeof(MainViewModel).GetField("<Protocol>k__BackingField", flags)!.SetValue(main, model);
        typeof(MainViewModel).GetMethod("InitializeProtocolAnalysis", flags)!.Invoke(main, null);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        model.ShowRequests(true);
        Assert.Single(model.RequestRows);
        model.IsDisplayPaused = true;
        port.ReplaceConnection();
        model.Refresh(force: true);
        Assert.Single(model.RequestRows);
        model.IsDisplayPaused = false;
        Assert.Empty(model.RequestRows);
        model.ShowRequests(false);
        Assert.Single(model.Frames);
    }

    [Fact]
    public async Task DroppedInputInvalidatesTheRequestWindowEvenIfNoNewFrameArrives()
    {
        await using var analyzer = new ModbusRtuAnalyzer(queueByteLimit: 8);
        var model = Model(analyzer);
        var read = ModbusRtuRequestBuilder.Read(1, 3, 0, 1);
        await Observe(analyzer, read, 1000);
        model.ShowRequests(true);
        Assert.Single(model.RequestRows);
        Assert.False(analyzer.TryEnqueue(new byte[9], ProtocolDirection.Rx, 1, _clock.Now));
        model.ResetStatistics();
        model.Refresh(force: true);
        Assert.Empty(model.RequestRows);
        await Observe(analyzer, read, 200);
        model.Refresh(force: true);
        Assert.Equal(1, Assert.Single(model.RequestRows).Activity.Count);
        model.ShowRequests(false);
        Assert.Equal(2, model.Frames.Count);
    }

    [Fact]
    public async Task PausingBetweenRefreshesKeepsTheSameWindowEvenWhenADropWasJustReported()
    {
        await using var analyzer = new ModbusRtuAnalyzer(queueByteLimit: 8);
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        model.ShowRequests(true);
        Assert.False(analyzer.TryEnqueue(new byte[9], ProtocolDirection.Rx, 1, _clock.Now));
        _clock.Now = _clock.Now.AddMilliseconds(200);
        model.Refresh();
        var visible = model.RequestRows.Select(row => row.Identifier).ToArray();
        model.IsDisplayPaused = true;
        Assert.Equal(visible, model.RequestRows.Select(row => row.Identifier));
        model.IsDisplayPaused = false;
        Assert.Empty(model.RequestRows);
    }

    [Fact]
    public async Task FirstRequestAfterClearAppearsOnNextTickWithoutAnOldWindow()
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        model.ShowRequests(true);
        model.Clear();
        _clock.Now = _clock.Now.AddMilliseconds(200);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(2, 3, 0, 1), 100);
        model.Refresh();
        Assert.Equal("2", Assert.Single(model.RequestRows).Unit);
    }

    [Fact]
    public async Task ExpiringASingleRequestDoesNotResetTheFilteredListUnderTheReader()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        var read = ModbusRtuRequestBuilder.Read(1, 3, 0, 1);
        await Observe(analyzer, read, 59500);
        await Observe(analyzer, read, 1500);
        await Observe(analyzer, read, 500);
        model.ShowRequests(true);
        model.OpenRequest(Assert.Single(model.RequestRows));
        model.SelectedFrame = model.Frames[1];
        var selected = model.SelectedFrame;
        var resets = 0;
        model.Frames.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };
        _clock.Now = _clock.Now.AddSeconds(1);
        model.Refresh();
        Assert.Equal(2, model.Frames.Count);
        Assert.Same(selected, model.SelectedFrame);
        Assert.Equal(0, resets);
    }

    [Fact]
    public async Task AddingOneRequestRangeKeepsExistingRowsAndTheirFocus()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 8, 1), 3000);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 10, 1), 2000);
        model.ShowRequests(true);
        var original = model.RequestRows[1];
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 9, 1), 1000);
        _clock.Now = _clock.Now.AddSeconds(1);
        model.Refresh();
        Assert.Equal(3, model.RequestRows.Count);
        Assert.Same(original, model.RequestRows[2]);
    }

    [Fact]
    public void CombinedReadWriteUsesBothHoldingRegisterNames()
    {
        var frame = new ModbusRtuFrame(1, 1, _clock.Now, ProtocolDirection.Tx,
            ModbusRtuRequestBuilder.ReadWriteMultiple(1, 10, 1, 20, new ushort[] { 1 }), ModbusFrameKind.Request, ModbusCrcStatus.Valid);
        var activity = Assert.Single(ModbusRequestActivity.Summarize(new[] { frame }, _clock.Now));
        var row = new ModbusRequestRow(activity, _clock.Now, new()
        {
            Points = [new() { Area = 3, Address = 10, Name = "Status" },
                new() { Area = 3, Address = 20, Name = "Target" },
                new() { Area = 4, Address = 10, Name = "Unrelated" }]
        });
        Assert.Contains("Status", row.Description);
        Assert.Contains("Target", row.Description);
        Assert.DoesNotContain("Unrelated", row.Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveViewsDropOldSessionAtNextTickEvenWithoutAnotherFrame(bool scoped)
    {
        await using var analyzer = new ProtocolAnalyzer();
        var model = Model(analyzer);
        long session = 1;
        model.CurrentReceiveSession = () => session;
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        model.ShowRequests(true);
        var row = Assert.Single(model.RequestRows);
        if (scoped) model.OpenRequest(row);
        session++;
        _clock.Now = _clock.Now.AddMilliseconds(200);
        model.Refresh();
        Assert.Empty(model.RequestRows);
        Assert.Empty(model.Frames);
        Assert.Null(model.SelectedFrame);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredGapDoesNotLeaveLastCaptureClickable(bool clickBeforeTick)
    {
        await using var analyzer = new ModbusRtuAnalyzer(queueByteLimit: 64);
        var model = Model(analyzer);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(1, 3, 0, 1), 1000);
        model.ShowRequests(true);
        var oldRow = Assert.Single(model.RequestRows);
        Assert.False(analyzer.TryEnqueue(new byte[65], ProtocolDirection.Rx, 1, _clock.Now));
        _clock.Now = _clock.Now.AddMilliseconds(200);
        await Observe(analyzer, ModbusRtuRequestBuilder.Read(2, 3, 0, 1), 100);
        if (clickBeforeTick) model.OpenRequest(oldRow);
        else model.Refresh();
        Assert.True(model.IsRequestSummary);
        Assert.Equal("2", Assert.Single(model.RequestRows).Unit);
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

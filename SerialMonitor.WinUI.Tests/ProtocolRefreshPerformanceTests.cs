using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ProtocolRefreshPerformanceTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private const int Capacity = ModbusRtuAnalyzer.DefaultHistoryCapacity;

    private async Task Feed(ModbusRtuAnalyzer analyzer, int first, int count, bool repeat = false)
    {
        var bytes = new byte[8 * count];
        for (int i = 0; i < count; i++)
            ModbusRtuRequestBuilder.Read(1, 3, repeat ? first : first + i, 1).CopyTo(bytes, i * 8);
        var through = analyzer.Snapshot(includeFrames: false).LastFrameId + count;
        Assert.True(analyzer.TryEnqueue(bytes, ProtocolDirection.Tx, 1, _clock.Now));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (analyzer.Snapshot(includeFrames: false).LastFrameId < through) await Task.Delay(5, timeout.Token);
    }

    private static void CheckRefreshCost(ProtocolViewModel model)
    {
        // Include the analyzer's array of 10,000 references and presentation overhead.
        // A second frame index or a new object per retained row blows this budget.
        long start = GC.GetAllocatedBytesForCurrentThread();
        model.Refresh();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(bytes, 0, 512 * 1024);
    }

    [Fact]
    public async Task OpeningAFullRequestWindowAvoidsRepeatedLargeTableGrowth()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };
        await Feed(analyzer, 0, Capacity);
        var start = GC.GetAllocatedBytesForCurrentThread();
        model.ShowRequests(true);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(Capacity, model.RequestRows.Count);
        Assert.InRange(bytes, 0, 5 * 1024 * 1024);
    }

    [Fact]
    public async Task OneNewRangeInAFullSummaryDoesNotReallocateTheWindow()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };
        model.ShowRequests(true);
        await Feed(analyzer, 0, Capacity);
        model.Refresh(force: true);
        var retained = model.RequestRows[10];
        var originalAge = retained.RecentRequest;
        for (int i = 0; i < 3; i++)
        {
            _clock.Now = _clock.Now.AddSeconds(1);
            await Feed(analyzer, Capacity + i, 1);
            CheckRefreshCost(model);
            Assert.Equal(Capacity, model.RequestRows.Count);
            Assert.Equal(i + 1, model.RequestRows[0].Key.Address);
            Assert.Equal(Capacity + i, model.RequestRows[^1].Key.Address);
            Assert.Same(retained, model.RequestRows[9 - i]);
            Assert.NotEqual(originalAge, retained.RecentRequest);
        }
        _clock.Now = _clock.Now.AddSeconds(58);
        model.Refresh();
        Assert.Equal(new[] { Capacity + 1, Capacity + 2 }, model.RequestRows.Select(r => r.Key.Address));
    }

    [Fact]
    public async Task ScopedPacketRefreshDoesNotReindexEveryUnansweredRequest()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };
        model.ShowRequests(true);
        await Feed(analyzer, 12, Capacity, repeat: true);
        model.Refresh(force: true);
        model.OpenRequest(Assert.Single(model.RequestRows));
        var selected = model.Frames[20];
        model.SelectedFrame = selected;
        _clock.Now = _clock.Now.AddSeconds(1);
        await Feed(analyzer, 12, 1);
        CheckRefreshCost(model);
        Assert.Equal(Capacity, model.Frames.Count);
        Assert.Same(selected, model.SelectedFrame);
        Assert.Equal(Capacity + 1, model.Frames[^1].Id);
    }

    [Fact]
    public async Task FullChronologicalPacketListReusesRetainedRowsDuringBatchRotation()
    {
        await using var analyzer = new ModbusRtuAnalyzer();
        var model = new ProtocolViewModel(analyzer) { RequestClock = _clock, IsVisible = true, SelectedViewIndex = 1 };
        await Feed(analyzer, 0, Capacity);
        model.Refresh();
        var row = model.Frames[500];
        model.SelectedFrame = row;
        _clock.Now = _clock.Now.AddMilliseconds(200);
        await Feed(analyzer, Capacity, 200);
        CheckRefreshCost(model);
        Assert.Same(row, model.Frames[300]);
        Assert.Same(row, model.SelectedFrame);
        Assert.Equal(201, model.Frames[0].Id);
        Assert.Equal(Capacity + 200, model.Frames[^1].Id);
    }
}

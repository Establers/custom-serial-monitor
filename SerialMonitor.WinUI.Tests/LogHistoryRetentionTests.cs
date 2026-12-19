using System.Diagnostics;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class LogHistoryRetentionTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(200_000)]
    [InlineData(1_000_000)]
    public async Task ProfileRoundTrip_PreservesHistoryCapacity(int capacity)
    {
        var path = Path.Combine(Path.GetTempPath(), $"serial-history-{Guid.NewGuid():N}.json");
        try
        {
            var service = new ProfileService();
            var profile = service.CreateDefaultProfile();
            profile.UiSettings.MaxVisibleLogLines = capacity;
            await service.SaveAsync(path, profile, CancellationToken.None);
            Assert.Equal(capacity, (await service.LoadAsync(path, CancellationToken.None)).UiSettings.MaxVisibleLogLines);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MillionLineHistory_CanFilterAndRestoreWithoutChangingRetention()
    {
        const int capacity = 1_000_000;
        var log = new LogViewModel(UiSettings.DefaultVisibleLogLines);
        var batch = new LogLine[1000];
        for (var start = 0; start < capacity; start += batch.Length)
        {
            for (var index = 0; index < batch.Length; index++)
            {
                var id = start + index;
                batch[index] = LogLine.Rx($"{(id % 1000 == 0 ? "ERROR" : "INFO")} packet {id:D8}");
            }
            log.AddRange(batch);
        }

        var timer = Stopwatch.StartNew();
        var filtering = log.SetViewFiltersAsync([new HighlightRule { Keyword = "ERROR", Enabled = true }]);
        var captureMs = timer.Elapsed.TotalMilliseconds;
        Assert.False(filtering.IsCompleted);
        Assert.True(await filtering);
        output.WriteLine($"1M filter: capture {captureMs:F1} ms, total {timer.Elapsed.TotalSeconds:F2} s");
        Assert.Equal(1000, log.CurrentVisibleLineCount);
        Assert.Equal(capacity, log.TotalRetainedLineCount);
        timer.Restart();
        Assert.True(await log.SetViewFiltersAsync([]));
        output.WriteLine($"1M ALL restore: {timer.Elapsed.TotalSeconds:F2} s");
        Assert.Equal(capacity, log.CurrentVisibleLineCount);
        Assert.Equal(capacity, log.TotalRetainedLineCount);
        Assert.Equal(0, log.DroppedVisibleLineCount);
        var restored = log.GetVisibleSearchContentSnapshot();
        Assert.Equal(1, restored[0].LineId);
        Assert.Equal(capacity, restored[^1].LineId);
    }

    [Fact]
    public void MillionLineHistory_RollsOverWithoutRebuildOrGrowingLiveMemory()
    {
        const int capacity = 1_000_000;
        var log = new LogViewModel(UiSettings.DefaultVisibleLogLines);
        var rebuilds = 0;
        log.TextRebuilt += (_, _) => rebuilds++;
        var batch = new LogLine[1000];
        var timestamp = DateTimeOffset.UtcNow;
        long baseline = GC.GetTotalMemory(true);
        long firstMemory = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            var timer = Stopwatch.StartNew();
            for (var start = 0; start < capacity; start += batch.Length)
            {
                for (var i = 0; i < batch.Length; i++)
                {
                    var id = pass * capacity + start + i;
                    // A 48-byte ASCII payload plus the default timestamp and RX prefix.
                    var text = $"packet {id:D8} temp=25.3 voltage=3.30 status=OK";
                    batch[i] = new LogLine(timestamp, LogDirection.Rx, text, System.Text.Encoding.UTF8.GetBytes(text));
                }
                log.AddRange(batch);
            }
            timer.Stop();
            var memory = GC.GetTotalMemory(true) - baseline;
            output.WriteLine($"Pass {pass + 1}: {timer.Elapsed.TotalSeconds:F2}s, managed retained delta {memory / 1048576.0:F1} MiB");
            Assert.Equal(48, batch[0].RawBytes!.Length);
            Assert.InRange(log.RetainedMemoryBytes, 1, log.RetainedMemoryByteLimit);
            Assert.InRange(log.VisibleCharacterCount, 64L * 1024 * 1024 + 1, LogViewMemoryPolicy.Default.VisibleCharacters);
            Assert.Equal(capacity, log.TotalRetainedLineCount);
            Assert.Equal(capacity, log.CurrentVisibleLineCount);
            if (pass == 0) firstMemory = memory;
            else Assert.True(memory < firstMemory + 32L * 1024 * 1024, "Live history memory must plateau after reaching capacity.");
        }
        Assert.Equal(0, rebuilds);
        Assert.Equal(2_000_000, log.DroppedVisibleLineCount);
        var snapshot = log.GetVisibleSearchContentSnapshot();
        Assert.Equal(2_000_001, snapshot[0].LineId);
        Assert.Contains("packet 02000000", snapshot[0].PayloadText);
        Assert.Equal(3_000_000, snapshot[^1].LineId);
        log.SetCapacity(1000);
        Assert.Equal(1000, log.CurrentVisibleLineCount);
        Assert.Equal(0, rebuilds);
        log.Clear();
        Assert.Empty(log.GetVisibleSearchContentSnapshot());
        log.AddRange([LogLine.Rx("after clear", isPartialRxSegment: true), LogLine.RxPartialTerminator()]);
        Assert.Single(log.GetVisibleSearchContentSnapshot());
        Assert.Contains("after clear", log.GetXtermTextSnapshot());
    }
}

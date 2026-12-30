using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class ConcurrentShutdownTests
{
    [Fact]
    public async Task LogStopRequestsDuringDisposalAllReturnAfterFlush()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ConcurrentLogStop");
        try
        {
            await using var writer = new FileLogWriter();
            await writer.StartAsync(directory.FullName, token);
            Assert.True(writer.TryEnqueue(Models.LogLine.System("last line")));
            var requests = new List<Task>();
            var requested = 0;
            writer.StatusChanged += (_, _) =>
            {
                if (writer.State != FileLogWriterState.Stopping || Interlocked.Exchange(ref requested, 1) != 0) return;
                requests.Add(writer.StopAsync(token));
                requests.Add(writer.StopAsync(token));
            };
            await writer.DisposeAsync();
            Assert.Equal(2, requests.Count);
            await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.Contains("last line", await File.ReadAllTextAsync(writer.LastLogFilePath!, token));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task DetectorStopsRequestedByTheFinalStatusNotificationCannotGetStuck()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync([], new(), token);
        var requests = new List<Task>();
        detector.StatusChanged += (_, _) =>
        {
            if (detector.IsRunning || requests.Count != 0) return;
            requests.Add(detector.StopAsync(token));
            requests.Add(detector.StopAsync(token));
        };
        await detector.DisposeAsync();
        Assert.Equal(2, requests.Count);
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.False(detector.IsRunning);
    }

    [Fact]
    public async Task BridgeStopsQueuedDuringDisposalCannotGetStuck()
    {
        var token = TestContext.Current.CancellationToken;
        await using var bridge = new SerialBridgeService();
        var requests = new List<Task>();
        bridge.StatusChanged += (_, _) =>
        {
            if (requests.Count != 0) return;
            requests.Add(bridge.StopAsync(token));
            requests.Add(bridge.StopAsync(token));
        };
        await bridge.DisposeAsync();
        Assert.Equal(2, requests.Count);
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.False(bridge.IsRunning);
    }
}

using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class SshDiagnosticTests
{
    [Fact]
    public void StallSeparatesActiveTabsAndOmitsClosedTabsAndExceptionMessages()
    {
        var saved = "";
        var history = new SshDiagnosticLog(text => saved = text);
        var old = history.CreateTab();
        var live = history.CreateTab();
        old.Record(SshStage.Connecting);
        live.Record(SshStage.Connecting);
        old.Record(SshStage.ConnectFailed, new IOException("private-device private-password"));
        old.Record(SshStage.Ended);
        live.Record(SshStage.Connected);
        live.Queued();
        live.Posted();
        live.Rendered();
        live.Queued();
        var before = saved;
        Assert.DoesNotContain("private", before);
        Assert.Contains("ConnectFailed", before);
        Assert.Contains("IOException", before);
        history.CaptureStall(1120, 73);
        var stall = Assert.Single(saved.Split('\n'), line => line.Contains("pendingMs="));
        Assert.Contains("tab=2 ", stall);
        Assert.Contains("queued=2 posted=1 rendered=1", stall);
        live.Record(SshStage.Ended);
        before = saved;
        history.CaptureStall(3000, 73);
        Assert.Equal(before, saved);
    }

    [Fact]
    public void ACorrectedLoginAndAnAutomaticRetryHaveDistinctAttemptNumbersOnOneTab()
    {
        var saved = "";
        var history = new SshDiagnosticLog(text => saved = text);
        var tab = history.CreateTab();
        for (var i = 0; i < 5; i++)
        {
            tab.Record(SshStage.Connecting);
            tab.Record(SshStage.ConnectFailed);
            tab.Record(SshStage.Ended);
        }
        tab.Record(SshStage.Connecting);
        tab.Record(SshStage.Connected);
        history.CaptureStall(1100, 74);
        Assert.Contains("attempt=6 ", saved.Split('\n')[^1]);
        Assert.Contains("stage=Connected ", saved.Split('\n')[^1]);
        tab.Record(SshStage.Retrying);
        history.CaptureStall(5100, 74);
        Assert.Contains("attempt=7 ", saved.Split('\n')[^1]);
        Assert.Contains("stage=Retrying ", saved.Split('\n')[^1]);
    }

    [Fact]
    public void LongStallsKeepLoginHistoryAndOnlyReportChangedInputCountsOrNewProbes()
    {
        var writes = new List<string>();
        var history = new SshDiagnosticLog(writes.Add);
        var tab = history.CreateTab();
        tab.Record(SshStage.Connecting);
        tab.Record(SshStage.Connected);
        tab.Input(queued: true);
        tab.Input(queued: false);
        Assert.Equal(2, writes.Count);
        history.CaptureStall(1000, 123);
        for (var i = 1; i <= 100; i++) history.CaptureStall(i * 60000L, 123);
        Assert.Equal(3, writes.Count);
        Assert.Contains("inputQueued=1 inputRejected=1", writes[^1]);
        Assert.Contains("probe=123 pendingMs=1000", writes[^1]);
        tab.Input(queued: true);
        history.CaptureStall(6060000, 123);
        Assert.Contains("inputQueued=2 inputRejected=1", writes[^1].Split('\n')[^1]);
        history.CaptureStall(1000, 456);
        Assert.Equal(5, writes.Count);
        Assert.Contains("probe=456 pendingMs=1000", writes[^1]);
        Assert.Contains("Connecting", writes[^1]);
    }

    [Fact]
    public void RepeatedReconnectsKeepOnlyRecentMetadata()
    {
        var saved = "";
        var tab = new SshDiagnosticLog(text => saved = text).CreateTab();
        tab.Record(SshStage.Connecting);
        for (var i = 0; i < 1000; i++) tab.Record(SshStage.Retrying);
        tab.Record(SshStage.Connected);
        Assert.DoesNotContain("Connecting", saved);
        Assert.Contains("Connected", saved);
        Assert.InRange(saved.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, 2, 32);
    }
}

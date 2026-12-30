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
        history.CaptureStall(1120);
        var stall = Assert.Single(saved.Split('\n'), line => line.Contains("pendingMs="));
        Assert.Contains("tab=2 ", stall);
        Assert.Contains("queued=2 posted=1 rendered=1", stall);
        live.Record(SshStage.Ended);
        before = saved;
        history.CaptureStall(3000);
        Assert.Equal(before, saved);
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

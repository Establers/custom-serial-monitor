using System.Text.Json;
using SerialMonitor.Core.Diagnostics;
using SerialMonitor.PortDiagnosticWorker;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class PortProbeProgressTests
{
    [Fact]
    public void ScanDeadlineAndStallLimitStayDistinctInV1Replies()
    {
        var expired = new ProbeProgress { Visited = 9, Examined = 111, Queries = 7 };
        Assert.False(expired.Stop(true, 1399));
        Assert.True(expired.Stop(false, 1400));
        var deadline = Read(expired);
        Assert.Equal(PortOwnerProbeStatus.Limited, deadline.Status);
        Assert.Empty(deadline.Owners);
        Assert.Contains("reason=scan-deadline workerMs=", deadline.Detail);
        Assert.Contains("visited=9 examined=111 queries=7 stalled=0", deadline.Detail);

        var stalled = new ProbeProgress { Visited = 2, Examined = 8 };
        Assert.Equal(25, ProbeProgress.QueryMilliseconds);
        for (var i = 1; i <= 8; i++)
        {
            stalled.Queries++;
            Assert.Equal(i == 8, stalled.QueryStalled());
        }
        Assert.True(stalled.Stop(true, 1500));
        var blocked = Read(stalled);
        Assert.Equal(PortOwnerProbeStatus.Limited, blocked.Status);
        Assert.Contains("reason=stall-limit", blocked.Detail);
        Assert.Contains("queries=8 stalled=8", blocked.Detail);
    }

    [Fact]
    public void EnumerationsKeepTheirOriginalResourceBounds()
    {
        var work = new ProbeProgress { Visited = 1024, Examined = 99999 };
        Assert.False(work.Stop(false, 200));
        Assert.True(work.Stop(true, 200));
        Assert.Contains("reason=process-limit", Read(work).Detail);
        work = new ProbeProgress { Visited = 1023, Examined = 99999 };
        Assert.False(work.Stop(true, 200));
        work.Examined++;
        Assert.True(work.Stop(false, 200));
        Assert.Contains("reason=handle-limit", Read(work).Detail);
        Assert.Contains("reason=process-list-full", Read(new() { Truncated = true }).Detail);
    }

    [Fact]
    public void PartialCoverageNeverCreatesAnOwnerOrSuppressesAVerifiedMatch()
    {
        var work = new ProbeProgress { Visited = 7, Examined = 20, Queries = 2 };
        Assert.Equal(PortOwnerProbeStatus.NotIdentified, Read(work).Status);
        work.ProcessUnavailable = 2;
        Assert.Contains("reason=process-unavailable", Read(work).Detail);
        work.AccessDenied = 1;
        Assert.Contains("reason=access-denied", Read(work).Detail);
        work.SnapshotUnavailable = 1;
        Assert.Contains("reason=snapshot-unavailable", Read(work).Detail);
        work.Oversized = 1;
        var partial = Read(work);
        Assert.Equal(PortOwnerProbeStatus.Limited, partial.Status);
        Assert.Equal(5, partial.SkippedProcesses);
        Assert.Contains("reason=snapshot-limit", partial.Detail);
        Assert.Contains("accessDenied=1 processUnavailable=2", partial.Detail);
        Assert.Empty(partial.Owners);
        Assert.False(work.QueryStalled());
        Assert.Contains("reason=query-timeout", Read(work).Detail);

        var confirmed = Read(work, new(12345, "owner.exe"));
        Assert.Equal(PortOwnerProbeStatus.Found, confirmed.Status);
        Assert.Equal(12345, Assert.Single(confirmed.Owners).ProcessId);
        var log = SerialConnectFailureDiagnostics.FormatProbe(confirmed, TimeSpan.FromMilliseconds(267));
        Assert.Contains("port=COM8 status=Found clientMs=267 skipped=5 reason=matched workerMs=", log);
        Assert.DoesNotContain("owner.exe", log);
        Assert.DoesNotContain("PID", log);
    }

    [Fact]
    public void ReasonPrefixAloneDoesNotAuthorizeFreeTextInDiagnosticFiles()
    {
        var probe = new PortOwnerProbeReport(1, "CNCA0", PortOwnerProbeStatus.Found,
            new[] { new PortOwnerProcess(12345, "SecretApp") }, Detail:
            "reason=matched owner=SecretApp pid=12345 workerMs=100 visited=4 visited=99 reason=SecretApp " +
            "stalled=-1 snapshotUnavailable=NotANumber truncated=2 queries=9");
        var line = SerialConnectFailureDiagnostics.FormatProbe(probe, TimeSpan.FromMilliseconds(105));
        Assert.Equal("port=CNCA0 status=Found clientMs=105 skipped=0 reason=matched workerMs=100 visited=4 queries=9", line);
        foreach (var invalid in new[] { "reason=SecretApp", "reason=matched\nSecretApp", "reason=matched\textra" })
        {
            var text = SerialConnectFailureDiagnostics.FormatProbe(probe with { Detail = invalid }, TimeSpan.Zero);
            Assert.EndsWith("reason=unspecified", text);
        }
    }

    [Fact]
    public async Task LatestFileRecordsLimitsAndNeverCopiesFreeTextOrInvalidPortNames()
    {
        var old = PortOwnerProbeReport.Empty("fixture-invalid", PortOwnerProbeStatus.Unavailable, "untrusted\nextra");
        var log = SerialConnectFailureDiagnostics.FormatProbe(old, TimeSpan.Zero);
        Assert.Contains("reason=unspecified", log);
        Assert.DoesNotContain("untrusted", log);
        Assert.DoesNotContain("fixture-invalid", log);

        var token = TestContext.Current.CancellationToken;
        var report = await new SerialConnectFailureDiagnostics().DiagnoseAsync(
            "COM99999", new UnauthorizedAccessException("original"), token);
        Assert.Equal(PortOwnerProbeStatus.PortNotPresent, report.OwnerProbe.Status);
        await RuntimeDiagnostics.FlushAsync(TimeSpan.FromSeconds(5));
        var text = await File.ReadAllTextAsync(Path.Combine(RuntimeDiagnostics.DirectoryPath, "last_port_owner_probe.txt"), token);
        Assert.Contains("port=COM99999 status=PortNotPresent", text);
        Assert.Contains("reason=port-not-present", text);
        Assert.DoesNotContain("original", text);
    }

    private static PortOwnerProbeReport Read(ProbeProgress metrics, PortOwnerProcess? owner = null)
    {
        var json = JsonSerializer.Serialize(metrics.Finish("COM8", owner), PortOwnerProbeProtocol.JsonOptions);
        var reply = WindowsPortOwnerProbeClient.ParseReply(json, "COM8", "COM8");
        Assert.Equal(1, reply.Version);
        Assert.InRange(reply.Detail!.Length, 1, 1024);
        return reply;
    }
}

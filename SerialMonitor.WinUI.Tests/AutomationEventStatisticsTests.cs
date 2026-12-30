using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class AutomationEventStatisticsTests
{
    private readonly EventStatistics _stats = new();
    private readonly AutomationEventStatistics _queries = new();
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private JsonElement Read(object filter)
    {
        var args = JsonSerializer.SerializeToElement(filter);
        AutomationArguments.Validate("event_stats", args);
        var result = _queries.Read(_stats, new("collecting", "hex", 0, 0, 0), args, Now, Token);
        return JsonSerializer.SerializeToElement(result, AutomationJson.Options);
    }

    [Fact]
    public void WindowKeepsEachConditionSeparateAndExcludesGapsAndOutsideHits()
    {
        _stats.ConnectionOpened("COM3");
        var rule = new EventRule { Name = "Alarm", Keyword = "AA", Mode = LogRuleMatchMode.Hex };
        void Record(int seconds, int count = 1) => _stats.Record(rule, Now.AddSeconds(seconds), _stats.ResetGeneration, count);
        Record(-601);
        Record(-600, 2);
        Record(-600);
        Record(-599);
        _stats.BreakIntervals();
        Record(-15);
        Record(-12);
        rule.Mode = LogRuleMatchMode.Terminal;
        rule.UseRegex = true;
        Record(-1);
        _stats.ConnectionOpened("COM4");
        Record(0);
        var all = Read(new { });
        Assert.Equal(9, all.Integer("total", 0));
        Assert.Equal(3, all.Integer("totalCount", 0));
        var page = Read(new { mode = "hex", port = "com3", name = "ALARM", lastMinutes = 10 });
        Assert.Equal(8, page.Integer("total", 0));
        Assert.Equal(6, page.Integer("matchedTotal", 0));
        Assert.False(page.GetProperty("partial").GetBoolean());
        var row = Assert.Single(page.GetProperty("rows").EnumerateArray());
        Assert.Equal(6, row.Integer("count", 0));
        Assert.Equal(Now.AddMinutes(-10), row.GetProperty("first").GetDateTimeOffset());
        Assert.Equal(Now.AddSeconds(-12), row.GetProperty("latest").GetDateTimeOffset());
        Assert.Equal(1000, row.GetProperty("minIntervalMs").GetDouble());
        Assert.Equal(2000, row.GetProperty("avgIntervalMs").GetDouble());
        Assert.Equal(3000, row.GetProperty("maxIntervalMs").GetDouble());
        var terminal = Assert.Single(Read(new { mode = "terminal", port = "COM4" }).GetProperty("rows").EnumerateArray());
        Assert.True(terminal.GetProperty("regex").GetBoolean());
        Assert.False(terminal.GetProperty("hasInterval").GetBoolean());
        Assert.False(terminal.TryGetProperty("avgIntervalMs", out _));
        Assert.Equal(9, _stats.Total);
    }

    [Fact]
    public void SharedQueriesExcludeEarlierConnectionsEvenOnTheSamePortAndCannotReuseLocalPages()
    {
        var rule = new EventRule { Name = "previous", Keyword = "SECRET" };
        _stats.ConnectionOpened("COM9");
        _stats.Record(rule, Now.AddSeconds(-12), _stats.ResetGeneration);
        _stats.ConnectionOpened("COM3");
        var old = _stats.ResetGeneration;
        _stats.Record(rule, Now.AddSeconds(-8), old);
        _stats.ConnectionOpened("COM3", autoReconnect: true);
        _stats.Record(rule, Now.AddSeconds(-6), old); // queued before reconnect
        rule.Name = "current";
        rule.Keyword = "AA";
        _stats.Record(rule, Now.AddSeconds(-1), _stats.ResetGeneration, 2);
        var local = Read(new { });
        Assert.Equal(5, local.Integer("total", -1));
        JsonElement Remote(string? snapshotId = null, int? lastMinutes = null, long sessionGeneration = 3)
        {
            var args = JsonSerializer.SerializeToElement(new { instanceId = "tab", port = "COM3", sessionGeneration, snapshotId, lastMinutes }, AutomationJson.Options);
            AutomationArguments.Validate("event_stats", args, allowReadScope: true);
            return JsonSerializer.SerializeToElement(_queries.Read(_stats, new("collecting", "terminal", 0, 0, 0), args, Now, Token), AutomationJson.Options);
        }
        var share = Remote();
        Assert.Equal(2, share.Integer("total", -1));
        Assert.DoesNotContain("SECRET", share.GetRawText());
        Assert.Equal("snapshot_expired", Assert.Throws<AutomationException>(() => Remote(local.String("snapshotId"))).Code);
        Assert.Equal("snapshot_expired", Assert.Throws<AutomationException>(() => Remote(share.String("snapshotId"), sessionGeneration: 4)).Code);
        Assert.Equal(2, Remote(lastMinutes: 10).Integer("matchedTotal", -1));
        _stats.Reset();
        Assert.Equal(0, Remote().Integer("total", -1));
    }

    [Fact]
    public void LiveUpdatesDoNotMoveFrozenPagesAndResetExpiresThem()
    {
        var first = new EventRule { Keyword = "first" };
        var second = new EventRule { Keyword = "second" };
        _stats.Record(first, Now.AddSeconds(-10), 0);
        _stats.Record(second, Now.AddSeconds(-5), 0);
        var page = Read(new { limit = 1, mode = "terminal" });
        Assert.Equal("second", page.GetProperty("rows")[0].String("name"));
        Assert.True(page.GetProperty("hasMore").GetBoolean());
        var snapshotId = page.String("snapshotId");
        _stats.Record(first, Now, 0);
        var next = Read(new { offset = page.Integer("nextOffset", 0), snapshotId });
        Assert.Equal("first", next.GetProperty("rows")[0].String("name"));
        Assert.Equal(1, next.GetProperty("rows")[0].Integer("count", 0));
        Assert.Equal("invalid_argument", Assert.Throws<AutomationException>(() => Read(new { mode = "hex", snapshotId })).Code);
        _stats.Reset();
        Assert.Equal("snapshot_expired", Assert.Throws<AutomationException>(() => Read(new { snapshotId })).Code);
        Assert.Empty(Read(new { lastMinutes = 10 }).GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public void WindowOverflowIsReportedWithoutTruncatingLifetimeCountsOrLosingSubMillisecondTiming()
    {
        var rule = new EventRule { Name = "frame", Keyword = "00", Mode = LogRuleMatchMode.Hex };
        for (var i = 0; i < EventStatistics.MaxRecentSamples + 2; i++)
            _stats.Record(rule, Now.AddTicks(-2L * i - 2), 0, 2);
        _stats.Record(rule, Now, 0);
        var recent = Read(new { lastMinutes = 1 });
        Assert.True(recent.GetProperty("historyTruncated").GetBoolean());
        Assert.True(recent.GetProperty("partial").GetBoolean());
        Assert.Equal(2 * EventStatistics.MaxRecentSamples - 1, recent.Integer("total", 0));
        var all = Read(new { });
        Assert.False(all.GetProperty("historyTruncated").GetBoolean());
        Assert.Equal(2 * (EventStatistics.MaxRecentSamples + 2) + 1, all.Integer("matchedTotal", 0));
        Assert.Equal(0.0002, all.GetProperty("rows")[0].GetProperty("avgIntervalMs").GetDouble(), 6);
    }

    [Fact]
    public async Task DetectorReportsActualTerminalAndHexHitsEvenWhenEventDetailsAreOff()
    {
        await using var detector = new EventDetector { CaptureEventDetails = false };
        EventRule[] rules = [
            new() { Name = "Alarm", Keyword = "ERROR", Mode = LogRuleMatchMode.Terminal },
            new() { Name = "Alarm", Keyword = "AA 55", Mode = LogRuleMatchMode.Hex, MatchDirection = EventMatchDirection.RxOnly }
        ];
        await detector.StartAsync(rules, new(), Token);
        detector.UpdateRuleMode(LogRuleMatchMode.Terminal);
        Assert.True(detector.TryEnqueue(LogLine.Rx("ERROR", "ERROR"u8.ToArray(), 1)));
        await detector.StopAsync(Token);
        await detector.StartAsync(rules, new(), Token);
        detector.UpdateRuleMode(LogRuleMatchMode.Hex);
        Assert.True(detector.TryEnqueue(LogLine.Rx("", [0xAA], 2, true, contentMode: LogRuleMatchMode.Hex)));
        Assert.True(detector.TryEnqueue(LogLine.Rx("", [0x55, 0xAA, 0x55], 3, true, contentMode: LogRuleMatchMode.Hex)));
        await detector.StopAsync(Token);
        var result = _queries.Read(detector.Statistics, new("disconnected", "hex", 0, 0, 0),
            JsonSerializer.SerializeToElement(new { }), DateTimeOffset.UtcNow, Token);
        var rows = JsonSerializer.SerializeToElement(result, AutomationJson.Options).GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(1, rows.Single(row => row.String("mode") == "terminal").Integer("count", 0));
        Assert.Equal(2, rows.Single(row => row.String("mode") == "hex").Integer("count", 0));
    }
}

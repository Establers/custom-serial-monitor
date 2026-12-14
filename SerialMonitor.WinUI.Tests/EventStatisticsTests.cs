using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class EventStatisticsTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Fact]
    public void TracksIntervalsWithoutRetainingLinesAndIgnoresBackwardsGaps()
    {
        var stats = new EventStatistics();
        var rule = new EventRule { Name = "test", Keyword = "X" };
        stats.Record(rule, Start);
        var first = stats.Read(-1)!;
        Assert.Null(Assert.Single(first.Rows).Average);
        Assert.Null(stats.Read(first.Revision));
        foreach (var ms in new[] { 10, 50, 40, 60 }) stats.Record(rule, Start.AddMilliseconds(ms));
        var row = Assert.Single(stats.Read(first.Revision)!.Rows);
        Assert.Equal(5, row.Count);
        Assert.Equal(Start, row.First);
        Assert.Equal(Start.AddMilliseconds(60), row.Latest);
        Assert.Equal(TimeSpan.FromMilliseconds(10), row.Minimum);
        Assert.Equal(TimeSpan.FromMilliseconds(20), row.Average);
        Assert.Equal(TimeSpan.FromMilliseconds(40), row.Maximum);
        Assert.Equal(1, first.Rows[0].Count);
    }

    [Fact]
    public void SortResetAndFirstOccurrenceAreIndependentOfTheEventListCapacity()
    {
        var stats = new EventStatistics();
        var view = new EventStatisticsViewModel(stats);
        var rule = new EventRule { Name = "frequent" };
        for (var i = 0; i < 100_000; i++) stats.Record(rule, Start);
        stats.Record(new EventRule { Name = "latest" }, Start.AddSeconds(1));
        view.Refresh();
        Assert.Equal("frequent", view.Rows[0].RuleName);
        Assert.Equal(100_001, stats.Read(-1)!.Total);
        Assert.Equal(TimeSpan.Zero, stats.Read(-1)!.Rows.Single(x => x.Rule.Name == "frequent").Average);
        view.SortIndex = 1;
        Assert.Equal("latest", view.Rows[0].RuleName);
        Assert.Equal("—", view.Rows[0].Minimum);
        view.ResetCommand.Execute(null);
        Assert.True(view.IsEmpty);
        Assert.Empty(view.Rows);
        Assert.False(view.ResetCommand.CanExecute(null));
        stats.Record(rule, Start.AddHours(1));
        view.Refresh();
        Assert.Equal("—", Assert.Single(view.Rows).Average);
        Assert.Equal(1, stats.Read(-1)!.Total);
    }

    [Fact]
    public void ChangedConditionsDoNotMergeAndNewGroupsAreBounded()
    {
        var stats = new EventStatistics();
        var rule = new EventRule { Name = "same", Keyword = "41" };
        stats.Record(rule, Start);
        rule.Mode = LogRuleMatchMode.Hex;
        stats.Record(rule, Start);
        rule.MatchDirection = EventMatchDirection.Both;
        stats.Record(rule, Start);
        Assert.Equal(3, stats.Read(-1)!.Rows.Length);
        for (var i = 0; i < EventStatistics.MaxGroups; i++)
            stats.Record(new EventRule { Name = $"condition-{i}" }, Start);
        stats.Record(rule, Start);
        var snapshot = stats.Read(-1)!;
        Assert.Equal(EventStatistics.MaxGroups, snapshot.Rows.Length);
        Assert.Equal(3, snapshot.Ungrouped);
        Assert.Equal(snapshot.Total, snapshot.Rows.Sum(r => r.Count) + snapshot.Ungrouped);
    }

    [Fact]
    public async Task StatisticsOnlyUsesLogTimePreservesNotificationsAndTriggersAndSurvivesReconnect()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        EventRule[] rules =
        [
            new() { Name = "count", Keyword = "ERR" },
            new() { Name = "notify", Keyword = "ERR", PopupNotificationEnabled = true, ShowInEventList = false },
            new() { Name = "both", Keyword = "ERR", SoundNotificationEnabled = true, TriggerSequenceName = "Check" }
        ];
        foreach (var ms in new[] { 0, 125 })
        {
            await detector.StartAsync(rules, new EventContextSettings(), token);
            Assert.True(detector.TryEnqueue(new LogLine(Start.AddMilliseconds(ms), LogDirection.Rx, "ERR")));
            await detector.StopAsync(token);
            Assert.True(detector.DetectedEvents.TryRead(out var notification));
            Assert.True(notification.PopupNotificationEnabled);
            Assert.True(detector.DetectedEvents.TryRead(out var both));
            Assert.True(both.SoundNotificationEnabled);
            Assert.Empty(both.MessageSegments);
            Assert.False(detector.DetectedEvents.TryRead(out _));
            Assert.True(detector.SequenceTriggerEvents.TryRead(out var trigger));
            Assert.Equal("Check", trigger.TriggerSequenceName);
            Assert.False(detector.CompletedEventContexts.TryRead(out _));
        }
        var snapshot = detector.Statistics.Read(-1)!;
        Assert.Equal(4, snapshot.Total);
        Assert.Equal(2, snapshot.Rows.Length);
        Assert.All(snapshot.Rows, row => Assert.Equal(TimeSpan.FromMilliseconds(125), row.Average));
        Assert.Equal(0, detector.ContextCapturesStartedCount);
    }
}

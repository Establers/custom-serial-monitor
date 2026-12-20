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
        stats.Record(rule, Start, stats.ResetGeneration);
        var first = stats.Read(-1)!;
        Assert.Null(Assert.Single(first.Rows).Average);
        Assert.Null(stats.Read(first.Revision));
        foreach (var ms in new[] { 10, 50, 40, 60 }) stats.Record(rule, Start.AddMilliseconds(ms), stats.ResetGeneration);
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
        for (var i = 0; i < 100_000; i++) stats.Record(rule, Start, stats.ResetGeneration);
        stats.Record(new EventRule { Name = "latest" }, Start.AddSeconds(1), stats.ResetGeneration);
        view.Refresh();
        Assert.Equal("latest", view.Rows[0].RuleName);
        Assert.Equal("—", view.Rows[0].Minimum);
        Assert.Equal("frequent", view.Rows[1].RuleName);
        Assert.Equal(100_001, stats.Read(-1)!.Total);
        Assert.Equal(TimeSpan.Zero, stats.Read(-1)!.Rows.Single(x => x.Rule.Name == "frequent").Average);
        stats.Record(rule, Start.AddSeconds(2), stats.ResetGeneration);
        view.Refresh();
        Assert.Equal("frequent", view.Rows[0].RuleName);
        view.ResetCommand.Execute(null);
        Assert.True(view.IsEmpty);
        Assert.Empty(view.Rows);
        Assert.False(view.ResetCommand.CanExecute(null));
        stats.Record(rule, Start.AddHours(1), stats.ResetGeneration);
        view.Refresh();
        Assert.Equal("—", Assert.Single(view.Rows).Average);
        Assert.Equal(1, stats.Read(-1)!.Total);
    }

    [Fact]
    public void ChangedConditionsDoNotMergeAndNewGroupsAreBounded()
    {
        var stats = new EventStatistics();
        var rule = new EventRule { Name = "same", Keyword = "41" };
        stats.Record(rule, Start, stats.ResetGeneration);
        rule.Mode = LogRuleMatchMode.Hex;
        stats.Record(rule, Start, stats.ResetGeneration);
        rule.MatchDirection = EventMatchDirection.Both;
        stats.Record(rule, Start, stats.ResetGeneration);
        Assert.Equal(3, stats.Read(-1)!.Rows.Length);
        for (var i = 0; i < EventStatistics.MaxGroups; i++)
            stats.Record(new EventRule { Name = $"condition-{i}" }, Start, stats.ResetGeneration);
        stats.Record(rule, Start, stats.ResetGeneration);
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
        Assert.All(snapshot.Rows, row =>
        {
            Assert.Equal(2, row.Count);
            Assert.Equal(Start, row.First);
            Assert.Equal(Start.AddMilliseconds(125), row.Latest);
            Assert.Null(row.Average);
        });
        Assert.Equal(0, detector.ContextCapturesStartedCount);
    }

    [Fact]
    public async Task QueuedReconnectExcludesOnlyTheGapAndKeepsLongConnectedIntervals()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(new[] { new EventRule { Keyword = "ERR" } }, new(), token);
        detector.Statistics.ConnectionOpened("COM3");
        void Match(int seconds) =>
            Assert.True(detector.TryEnqueue(new LogLine(Start.AddSeconds(seconds), LogDirection.Rx, "ERR")));
        Match(0);
        Match(1);
        Assert.True(detector.TryEnqueue(LogLine.RxStreamBoundary()));
        detector.Statistics.ConnectionOpened("COM3", autoReconnect: true);
        Match(601);
        Match(603);
        // Input loss can also introduce a boundary, without a successful reconnect.
        Assert.True(detector.TryEnqueue(LogLine.RxStreamBoundary()));
        Match(2000);
        Match(2300);
        await detector.StopAsync(token);

        var snapshot = detector.Statistics.Read(-1)!;
        Assert.Equal(1, snapshot.AutoReconnects);
        var row = Assert.Single(snapshot.Rows);
        Assert.Equal(6, row.Count);
        Assert.Equal(Start, row.First);
        Assert.Equal(Start.AddSeconds(2300), row.Latest);
        Assert.Equal(TimeSpan.FromSeconds(1), row.Minimum);
        Assert.Equal(TimeSpan.FromSeconds(101), row.Average);
        Assert.Equal(TimeSpan.FromSeconds(300), row.Maximum);
    }

    [Fact]
    public async Task PortChangesSeparateIdenticalRulesAndReturningToAPortStartsANewInterval()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        foreach (var (port, seconds) in new[] { ("com3", 0), ("COM4", 30), ("COM3", 60) })
        {
            await detector.StartAsync(new[] { new EventRule { Keyword = "ERR" } }, new(), token);
            detector.Statistics.ConnectionOpened(port);
            Assert.True(detector.TryEnqueue(new LogLine(Start.AddSeconds(seconds), LogDirection.Rx, "ERR")));
            await detector.StopAsync(token);
        }
        var view = new EventStatisticsViewModel(detector.Statistics);
        view.Refresh(EventCollectionState.Disconnected);
        Assert.Equal(2, view.Rows.Count);
        Assert.Equal("COM3", view.Rows[0].Port);
        Assert.Equal("2", view.Rows[0].Count);
        Assert.Equal("—", view.Rows[0].Maximum);
        Assert.Equal("COM4", view.Rows[1].Port);
        view.ResetCommand.Execute(null);
        Assert.Empty(view.Rows);
        Assert.Equal(0, detector.Statistics.Total);
    }

    [Fact]
    public void StatusFollowsConnectionAndPauseEvenWithoutMatchesAndResetRejectsOldInputs()
    {
        var stats = new EventStatistics();
        var view = new EventStatisticsViewModel(stats);
        var rule = new EventRule { Keyword = "ERR" };
        stats.ConnectionOpened("COM7");
        view.Refresh(EventCollectionState.Collecting);
        var active = view.Status;
        Assert.Contains("COM7", active);
        Assert.False(view.ResetCommand.CanExecute(null));
        view.Refresh(EventCollectionState.ViewPaused);
        Assert.NotEqual(active, view.Status);
        var beforeReset = stats.ResetGeneration;
        stats.Record(rule, Start, beforeReset);
        view.Refresh(EventCollectionState.Reconnecting);
        Assert.True(view.ResetCommand.CanExecute(null));
        Assert.Single(view.Rows);
        view.ResetCommand.Execute(null);
        stats.Record(rule, Start.AddSeconds(1), beforeReset);
        Assert.Equal(0, stats.Total);
        stats.Record(rule, Start.AddSeconds(2), stats.ResetGeneration);
        view.Refresh(EventCollectionState.Disconnected);
        Assert.DoesNotContain("COM7", view.Status);
        Assert.Equal("COM7", Assert.Single(view.Rows).Port);
        Assert.Equal(1, stats.Total);
        Assert.Equal("—", view.Rows[0].Average);
    }

    [Fact]
    public void ResetClearsAutomaticReconnectsEvenWhenNoEventsMatched()
    {
        var stats = new EventStatistics();
        var view = new EventStatisticsViewModel(stats);
        stats.ConnectionOpened("COM7");
        view.Refresh(EventCollectionState.Collecting);
        Assert.False(view.ResetCommand.CanExecute(null));
        stats.ConnectionOpened("COM7", autoReconnect: true);
        view.Refresh(EventCollectionState.Disconnected);
        Assert.True(view.IsEmpty);
        Assert.True(view.ResetCommand.CanExecute(null));
        view.ResetCommand.Execute(null);
        Assert.Equal(0, stats.Read(-1)!.AutoReconnects);
        Assert.False(view.ResetCommand.CanExecute(null));
    }

    [Fact]
    public async Task ResetDuringBurstDoesNotDropNotificationsOrCountOldMatches()
    {
        var token = TestContext.Current.CancellationToken;
        await using var detector = new EventDetector { CaptureEventDetails = false };
        await detector.StartAsync(new[] { new EventRule { Keyword = "ERR", PopupNotificationEnabled = true } }, new(), token);
        for (var i = 0; i < 1000; i++) Assert.True(detector.TryEnqueue(LogLine.Rx("ERR")));
        detector.Statistics.Reset();
        Assert.True(detector.TryEnqueue(new LogLine(Start, LogDirection.Rx, "ERR")));
        await detector.StopAsync(token);
        var row = Assert.Single(detector.Statistics.Read(-1)!.Rows);
        Assert.Equal(1, row.Count);
        Assert.Equal(Start, row.First);
        Assert.Null(row.Average);
        Assert.Equal(1001, detector.DetectedEventCount);
        var notifications = 0;
        while (detector.DetectedEvents.TryRead(out _)) notifications++;
        Assert.Equal(1001, notifications);
    }
}

using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class MainViewModelHealthSummaryTests
{
    [Theory]
    [InlineData(0, 0, 0, "00:00:00")]
    [InlineData(1, 2, 3, "01:02:03")]
    [InlineData(24, 0, 0, "24:00:00")]
    [InlineData(123, 45, 59, "123:45:59")]
    public void FormatUptime_ShowsTotalHoursWithoutWrapping(int hours, int minutes, int seconds, string expected)
    {
        var elapsed = new TimeSpan(hours, minutes, seconds);

        Assert.Equal(expected, MainViewModel.FormatUptime(elapsed));
    }

    [Fact]
    public void CreateHealthReasonSummary_NoReasons_ReturnsNoIssuesText()
    {
        var summary = MainViewModel.CreateHealthReasonSummary(
            [],
            maxVisibleReasons: 5,
            "No issues",
            "+{0} more");

        Assert.Equal("No issues", summary);
    }

    [Fact]
    public void CreateHealthReasonSummary_WithinLimit_ReturnsEveryReason()
    {
        string[] reasons = ["one", "two", "three"];

        var summary = MainViewModel.CreateHealthReasonSummary(
            reasons,
            maxVisibleReasons: 5,
            "No issues",
            "+{0} more");

        Assert.Equal(string.Join(Environment.NewLine, reasons), summary);
    }

    [Fact]
    public void CreateHealthReasonSummary_OverLimit_TruncatesAndReportsHiddenCount()
    {
        string[] reasons = ["one", "two", "three", "four", "five", "six", "seven"];

        var summary = MainViewModel.CreateHealthReasonSummary(
            reasons,
            maxVisibleReasons: 5,
            "No issues",
            "+{0} more");

        Assert.Equal(
            string.Join(Environment.NewLine, reasons.Take(5).Append("+2 more")),
            summary);
        Assert.DoesNotContain("six", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("seven", summary, StringComparison.Ordinal);
    }
}

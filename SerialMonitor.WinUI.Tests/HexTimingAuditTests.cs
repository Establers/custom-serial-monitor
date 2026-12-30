using System.Diagnostics;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Tests;

public sealed class HexTimingAuditTests
{
    private static long At(int ms) => (long)Math.Ceiling(ms * Stopwatch.Frequency / 1000d);

    [Theory]
    [InlineData(4, false, false, true)]
    [InlineData(15, false, false, false)]
    [InlineData(37, true, true, false)]
    [InlineData(4, true, false, true)]
    [InlineData(4, false, true, true)]
    public void SenderDriverAndParserAreIndependent(int gap, bool driverSplit, bool parserSplit, bool senderValid)
    {
        byte[][] expected = [new byte[489]];
        HexTestWrite[] writes = [new(51, 2, 207, 0, 0), new(51, 3, 489, At(gap), At(gap))];
        HexTestRead[] reads = [new(207, driverSplit, At(15)), new(282, true, At(gap + 15))];
        byte[][] output = parserSplit ? [new byte[207], new byte[282]] : [new byte[489]];
        var audit = HexTimingAudit.Compare(expected, writes, reads, output, 15);
        Assert.Equal(senderValid, audit.SenderValid);
        Assert.Equal(new[] { 489 }, audit.Planned);
        Assert.Equal(driverSplit ? new[] { 207, 489 } : [489], audit.Native);
        Assert.Equal(parserSplit ? new[] { 207, 489 } : [489], audit.Displayed);
        if (!senderValid || driverSplit || parserSplit)
            Assert.Contains(audit.Report, line => line.StartsWith("HEX edge offset=207 ", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingBoundaryAndMultipleSplitsReportOriginalOffsetsEvenWhenCountsMatch()
    {
        byte[][] expected = [new byte[3], new byte[2], new byte[1]];
        HexTestWrite[] writes =
        [
            new(0, 0, 1, 0, 0), new(0, 1, 2, At(25), At(25)), new(0, 2, 3, At(60), At(60)),
            new(1, 0, 5, At(61), At(61)), new(2, 0, 6, At(63), At(63))
        ];
        HexTestRead[] reads = [new(1, true, At(15)), new(1, true, At(40)),
            new(4, true, At(78), HexBoundaryRisk.PossibleMerge)];
        byte[][] output = [new byte[1], new byte[1], new byte[4]];
        var audit = HexTimingAudit.Compare(expected, writes, reads, output, 15);
        Assert.False(audit.SenderValid);
        Assert.Equal(audit.Planned.Length, audit.Displayed.Length);
        Assert.NotEqual(audit.Planned, audit.Displayed);
        Assert.Equal(audit.Native, audit.Displayed);
        foreach (int offset in new[] { 1, 2, 3, 5 })
            Assert.Contains(audit.Report, line => line.StartsWith($"HEX edge offset={offset} ", StringComparison.Ordinal));
        Assert.Contains(audit.Report, line => line.Contains("risk=PossibleMerge", StringComparison.Ordinal));
    }
}

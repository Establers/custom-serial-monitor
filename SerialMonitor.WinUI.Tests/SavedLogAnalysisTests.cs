using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services.LogAnalysis;

namespace SerialMonitor.WinUI.Tests;

public sealed class SavedLogAnalysisTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("SavedLogs-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Stamp = "[2026-11-12 10:11:12.";
    private const string Request = "01 03 00 00 00 02 C4 0B";
    private const string Reply = "01 03 04 00 FA 00 31 1B D6";

    private string FileOf(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private SavedLogAnalysis Open(string[] paths, LogRule[]? rules = null, ProtocolKind? kind = null)
    {
        var files = SavedLogSource.Inspect(paths, Token);
        var run = new SavedLogAnalysis(new(files, new(kind != null, kind != null)));
        run.Build(rules ?? [], kind, _ => { }, Token);
        return run;
    }

    [Fact]
    public void RulesAreLocalAndRetainEventPositionsBeyondTheLiveWindow()
    {
        var path = Path.Combine(_dir, "sample");
        File.WriteAllLines(path, Enumerable.Range(1, 70_137).Select(i => $"{Stamp}012] RX < 온도 {i} FAULT "));
        var rule = new LogRule { Keyword = "FAULT $", UseRegex = true, UseForEvent = true,
            UseAsViewFilter = true, TriggerSequenceName = "must not run", TrayNotificationEnabled = true };
        using var run = Open([path], [rule]);
        rule.Keyword = "changed";
        var result = Assert.Single(run.Rules.Results);
        Assert.Equal(70137, result.Count);
        Assert.Equal(70137, run.Source.Rows);
        Assert.Equal([1L, 2, 3], result.Rows.Page(0, 3));
        Assert.Equal([70136L, 70137], result.Rows.Page(70135, 8));
        using var page = run.Source.OpenCursor(Token);
        foreach (var i in new[] { 1, 63, 64, 65, 4096, 32767, 65432, 70137, 173 })
        {
            Assert.Equal($"온도 {i} FAULT ", page.Read(i).Body);
            Assert.Equal(i - 1, result.Rows.Rank(i));
            Assert.True(result.Rows.Contains(i));
        }
        using var hits = run.Search("70136 fault", false, result.Rows, _ => { }, Token);
        Assert.Equal([70136L], hits.Page(0, 10));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => run.PrepareRules([rule], _ => { }, canceled.Token));
        Assert.Same(result, Assert.Single(run.Rules.Results));
        run.ReplaceRules(run.PrepareRules([rule], _ => { }, Token)).Dispose();
        Assert.Equal(0, run.Rules.Events);
    }

    [Fact]
    public void ExternalInputAndBadRowsDoNotLeakAcrossBoundaries()
    {
        var path = FileOf("uart.log", Stamp + "001] TX > A", Stamp + "011] RX < AA", Stamp + "030] EXT RX < AA",
            Stamp + "031] MARK > AA", Stamp + "040] SYS AA", "unknown", Stamp + "008] RX < AA");
        using var run = Open([path], [new() { MatchDirection = HighlightMatchDirection.DeviceRx, Keyword = "AA", UseForEvent = true },
            new() { MatchDirection = HighlightMatchDirection.ExternalTx, Keyword = "AA", UseForEvent = true }]);
        Assert.Equal(3, run.Rules.Events);
        Assert.Equal(1, run.Excluded);
        Assert.Equal(6, run.FirstExcluded);
        Assert.Null(run.Rules.Results[0].Statistics!.Value.Minimum);
        Assert.Equal(1, run.PreviousTx(4));
        Assert.Equal(0, run.PreviousTx(7));
        using var cursor = run.Source.OpenCursor(Token);
        Assert.Equal(7, cursor.AtTime(new DateTime(2026, 11, 12, 10, 11, 12, 7), Token));
        Assert.True(cursor.Read(3).Line!.IsExternalInput);
        using var hits = run.Search("AA", true, null, _ => { }, Token);
        Assert.Equal(5, hits.Count);
    }

    [Fact]
    public void HexHitsCountNonOverlappingMatchesAndOnlyDistinctIntervals()
    {
        var path = FileOf("uart.log", Stamp + "001] RX < AA 55 AA 55", Stamp + "021] RX < AA 55",
            Stamp + "022] RX < BAD AA 55", Stamp + "076] RX < AA 55");
        using var run = Open([path], [new() { Keyword = "AA 55", Mode = LogRuleMatchMode.Hex, UseForEvent = true }], ProtocolKind.ModbusRtu);
        var result = Assert.Single(run.Rules.Results);
        Assert.Equal(4, result.Count);
        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(20), result.Statistics!.Value.Average);
        Assert.Equal(1, run.Excluded);
    }

    [Fact]
    public void ModbusCrossesConsecutiveRotationsAndRetainsSourceAndReply()
    {
        string a = FileOf("bus.log", Stamp + "000] TX > " + Request, Stamp + "012] RX < 01 03 04");
        string b = FileOf("bus_001.log", Stamp + "013] RX < 00 FA 00 31 1B D6", Stamp + "090] RX < 01 02");
        using var run = Open([b, a], kind: ProtocolKind.ModbusRtu);
        var packets = run.Packets!;
        Assert.Equal(3, packets.Count);
        Assert.Equal(1, packets.Replies);
        Assert.Equal(2, packets.At(1).RelatedId);
        Assert.Equal(1, packets.At(2).RelatedId);
        Assert.Equal(2, packets.At(2).First);
        Assert.Equal(3, packets.At(2).Last);
        Assert.Equal(3, run.Source.FileRow("bus_001.log", 1));
        Assert.Equal(0, run.Source.FileRow("bus.log", 3));
        using var cursor = run.Source.OpenCursor(Token);
        Assert.Equal(2, packets.Find(cursor.Read(3)));
        var frame = Assert.IsType<ModbusRtuFrame>(packets.Read(2, cursor, Token));
        Assert.Equal("01030400FA00311BD6", Convert.ToHexString(frame.Bytes.Span));
        Assert.Equal(TimeSpan.FromMilliseconds(12), frame.ResponseMatch?.ObservedDelay);
        Assert.Equal(12, Assert.Single(packets.Recent(2, cursor, Token)).AverageMs);
        Assert.Equal(1, packets.Incomplete);
        Assert.Equal(3, Assert.Single(packets.Errors.Page(0,10)));
    }

    [Fact]
    public void ArchivedPacketsKeepEarlyPairsAndLateCrcErrorsAcrossDiskPages()
    {
        var path = Path.Combine(_dir, "rotated.log");
        using (var output = new StreamWriter(path))
        {
            var start = new DateTime(2026, 12, 1, 23, 59, 59);
            for (int i = 0; i < 5100; i++)
            {
                output.WriteLine($"[{start.AddMilliseconds(i * 100):yyyy-MM-dd HH:mm:ss.fff}] TX > {Request}");
                output.WriteLine($"[{start.AddMilliseconds(i * 100 + 5):yyyy-MM-dd HH:mm:ss.fff}] RX < {Reply}");
            }
            output.WriteLine($"[{start.AddMinutes(10):yyyy-MM-dd HH:mm:ss.fff}] RX < {Reply[..^2]}D7");
        }
        using var run = Open([path], kind: ProtocolKind.ModbusRtu);
        var packets = run.Packets!;
        Assert.Equal(10201, packets.Count);
        Assert.Equal(5100, packets.Replies);
        Assert.Equal(1, packets.CrcErrors);
        using var cursor = run.Source.OpenCursor(Token);
        Assert.Equal(2, packets.At(1).RelatedId);
        Assert.Equal(10200, packets.Find(cursor.Read(10200)));
        Assert.Equal(ProtocolFrameStatus.CrcError, packets.Read(10201, cursor, Token).Status);
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => run.PreparePackets(ProtocolKind.BacnetMstp, _ => stop.Cancel(), stop.Token));
        Assert.Same(packets, run.Packets);
    }

    [Fact]
    public void MissingSegmentClearsRequestsAndIdleUsesFileTime()
    {
        string a = FileOf("bus.log", Stamp + "000] TX > " + Request);
        string b = FileOf("bus_002.log", Stamp + "010] RX < " + Reply, Stamp + "011] RX < 01 03", Stamp + "200] RX < 04 00 FA 00 31 1B D6");
        using var run = Open([a, b], kind: ProtocolKind.ModbusRtu);
        Assert.False(run.Source.Files[1].Continues);
        Assert.Equal(0, run.Packets!.Replies);
        Assert.True(run.Packets.Count >= 4);
    }

    [Fact]
    public void ExportGroupTerminatorPreservesIntervalsAndRequestContinuity()
    {
        var path = FileOf("export.log", Stamp + "010] TX > " + Request, Stamp + "014] RX < ", Stamp + "017] RX < " + Reply);
        using var run = Open([path], kind: ProtocolKind.ModbusRtu);
        Assert.True(run.Source.Files[0].SuggestRxHex);
        Assert.Equal(1, run.Packets!.Replies);
        Assert.Equal(0, run.Excluded);
    }

    [Theory]
    [InlineData("RX data gap: 12 byte(s) omitted before parser input.")]
    [InlineData("RX data gap: the serial driver reported an overrun. The number of lost bytes is unknown.")]
    [InlineData("VIEW PAUSE FAILED - 12 records omitted")]
    [InlineData("VIEW RESUMED - PS 15 during 00:00:02; no records skipped by the pause file option")]
    public void RecordedDiscontinuityBreaksEveryCrossRecordAssociation(string boundary)
    {
        var path = FileOf("gap.log", Stamp + "000] RX < " + Reply, Stamp + "010] TX > " + Request,
            Stamp + "011] SYS " + boundary, Stamp + "025] RX < " + Reply);
        using var run = Open([path], [new() { Keyword = "01 03 04", Mode = LogRuleMatchMode.Hex, UseForEvent = true }],
            ProtocolKind.ModbusRtu);
        Assert.Equal(0, run.Packets!.Replies);
        Assert.Equal(0, run.PreviousTx(4));
        var stats = run.Rules.Results[0].Statistics!.Value;
        Assert.Equal(2, stats.Count);
        Assert.Null(stats.Average);
    }

    [Fact]
    public void StopOnFinalSearchProgressCannotPublishResults()
    {
        var path = FileOf("cancel.log", Stamp + "001] RX < temperature");
        using var run = Open([path]);
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
        {
            using var canceled = run.Search("temp", false, null, _ => stop.Cancel(), stop.Token);
        });
        using var retry = run.Search("temp", false, null, _ => { }, Token);
        Assert.Equal(1, retry.Count);
    }

    [Fact]
    public void PreviewedContentsCannotBeReplacedBeforeAnalysis()
    {
        string path = FileOf("edit.log", Stamp + "004] RX < AA 55");
        var source = SavedLogSource.Inspect(new[] { path }, Token);
        FileOf("edit.log", Stamp + "004] RX < 11 22");
        using var run = new SavedLogAnalysis(new(source, new(true, true)));
        Assert.Throws<IOException>(() => run.Build([], null, _ => { }, Token));
        Assert.False(run.Complete);
    }

    [Fact]
    public void BacnetMultipleFramesAndPadKeepOriginalOffsets()
    {
        const string frame = "55 FF 03 01 02 00 03 C8 41 42 43 2F 9F";
        string path = FileOf("bacnet.log", Stamp + "000] RX < " + frame + " FF " + frame);
        using var run = Open([path], kind: ProtocolKind.BacnetMstp);
        var packets = run.Packets!;
        Assert.Equal(2, packets.Count);
        Assert.Equal(14, packets.At(2).ByteOffset);
        using var cursor = run.Source.OpenCursor(Token);
        Assert.Equal(ProtocolCrcStatus.Valid, packets.Read(2, cursor, Token).CrcStatus);
        Assert.Equal(packets.Read(1, cursor, Token).Bytes.ToArray(), packets.Read(2, cursor, Token).Bytes.ToArray());
    }

    [Fact]
    public void SnapshotDetectsEditsAndIgnoresLaterAppends()
    {
        var path = FileOf("terminal.txt", Stamp + "000] RX < AA 55");
        using var run = Open([path]);
        File.AppendAllText(path, Stamp + "100] TX > extra\n");
        using (var cursor = run.Source.OpenCursor(Token)) Assert.Null(cursor.Read(1).Line!.RawBytes);
        Assert.Equal(1, run.Source.Rows);
        FileOf("terminal.txt", Stamp + "000] RX < BB 55");
        using var second = run.Source.OpenCursor(Token);
        Assert.Throws<IOException>(() => second.Read(1));
        Assert.Throws<InvalidDataException>(() => SavedLogSource.Inspect(new[] { FileOf("ssh.log", "shell output") }, Token));
    }

    [Fact]
    public async Task WholeFileBeyondLiveRetentionAndExportedResults()
    {
        var path = Path.Combine(_dir, "large.log");
        bool extended = Environment.GetEnvironmentVariable("SERIAL_ANALYSIS_LARGE") == "1";
        int count = extended ? 100_000_017 : 1_000_017;
        using (var output = new StreamWriter(path))
        {
            for (int i = 1; i <= count; i++)
            {
                Token.ThrowIfCancellationRequested();
                output.Write(Stamp);
                output.Write("012] RX < sample temperature 23.2 row ");
                output.Write(i);
                output.WriteLine(i % 100 == 1 ? " FAULT" : " OK");
            }
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var run = Open([path], [new() { Keyword = "FAULT", UseForEvent = true }]);
        var elapsed = watch.Elapsed;
        Assert.Equal(count, run.Source.Rows);
        Assert.Equal((count + 99) / 100, run.Rules.Events);
        using var cursor = run.Source.OpenCursor(Token);
        foreach (var row in new[] { 1, 999999, 1000000, 1000001, count })
            Assert.Equal($"sample temperature 23.2 row {row}" + (row % 100 == 1 ? " FAULT" : " OK"), cursor.Read(row).Body);
        var matches = run.Rules.Results[0].Rows;
        Assert.Equal(count - 16, Assert.Single(matches.Page(matches.Count - 1, 1)));
        var dest = Path.Combine(_dir, "matches.log");
        await run.ExportAsync(dest, matches, _ => { }, Token);
        Assert.Equal(matches.Count, File.ReadLines(dest).LongCount());
        await Assert.ThrowsAsync<IOException>(() => run.ExportAsync(path, null, _ => { }, Token));
        if (extended) Assert.True(run.Source.Length > 4L * 1024 * 1024 * 1024);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"rows={count} bytes={run.Source.Length} events={run.Rules.Events} index={run.IndexSize} scan={elapsed} peakWS={System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64}");
    }

    [Fact]
    public void RegexStillWorksAfterTxAndOnlyRecordedMarkersAreMarkers()
    {
        var path = FileOf("term.log", Stamp + "001] RX < error 1", Stamp + "010] TX > status",
            Stamp + "020] RX < error 2", Stamp + "030] MARK > here", Stamp + "040] RX < MARK > here");
        using var run = Open([path], [new() { Keyword = @"error \d", UseRegex = true, UseForEvent = true }]);
        Assert.Equal(2, run.Rules.Events);
        using var markers = run.Search("", true, null, _ => { }, Token, markers: true);
        Assert.Equal(4, Assert.Single(markers.Page(0, 10)));
    }

    [Fact]
    public void IncompleteAndOverlongLinesCannotTriggerRules()
    {
        string path = FileOf("long.log", Stamp + "011] RX < FAULT" + new string('z', SavedRecord.MaxRecordBytes + 1),
            Stamp + "012] RX < FAULT");
        File.AppendAllText(path, Stamp + "013] RX < FAULT");
        using var run = Open([path], [new() { Keyword = "FAULT", UseForEvent = true }]);
        Assert.Equal(3, run.Source.Rows);
        Assert.Equal(2, run.Excluded);
        Assert.Equal(1, run.Rules.Events);
        using var cursor = run.Source.OpenCursor(Token);
        Assert.Equal(RecordIssue.TooLong, cursor.Read(1).Issue);
        Assert.Equal(RecordIssue.Incomplete, cursor.Read(3).Issue);
        Assert.Equal("FAULT", cursor.Read(2).Body);
    }

    [Fact]
    public void TxIndexFailureOnFinalFlushCannotPublishComplete()
    {
        // Exactly 513 groups. The first disk write is deferred to Finish().
        string path = Path.Combine(_dir, "late-failure.log");
        File.WriteAllLines(path, Enumerable.Repeat(Stamp + "011] TX > test", 512 * 64 + 1));
        var files = SavedLogSource.Inspect(new[] { path }, Token);
        using var run = new SavedLogAnalysis(new(files, new(false, false), new AnalysisStorage(_dir, () => 0)));
        Assert.Throws<AnalysisSpaceException>(() => run.Build([], null, _ => { }, Token));
        Assert.False(run.Complete);
        Assert.Equal(32769, run.Source.Rows);
        Assert.Equal(0, run.PreviousTx(32769));
        Assert.Empty(run.Rules.Results);
        Assert.Null(run.Packets);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.idx"));
    }

    [Fact]
    public void FailedRecheckKeepsOriginalIndexesAndDisposesPartialWrites()
    {
        var path = Path.Combine(_dir, "dense.log");
        File.WriteAllLines(path, Enumerable.Repeat(Stamp + "000] RX < error", 70_000));
        var files = SavedLogSource.Inspect(new[] { path }, Token);
        int calls = 0;
        var storage = new AnalysisStorage(_dir, () => ++calls == 1 ? AnalysisStorage.ReserveBytes + 12288 : 0);
        using var run = new SavedLogAnalysis(new(files, new(false, false), storage));
        run.Build([new() { Keyword = "absent", UseForEvent = true }], null, _ => { }, Token);
        var original = run.Rules;
        Assert.Throws<AnalysisSpaceException>(() =>
            run.PrepareRules([new() { Keyword = "error", UseForEvent = true }], _ => { }, Token));
        Assert.Equal(2, calls);
        Assert.Same(original, run.Rules);
        Assert.True(run.Complete);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.idx"));
    }

    [Fact]
    public async Task CanceledAnalysisKeepsOnlyPublishedSourcePagesAndExportIsAtomic()
    {
        var path = Path.Combine(_dir, "capture.log");
        File.WriteAllLines(path, Enumerable.Repeat(Stamp + "011] RX < OK", 140_000));
        var next = FileOf("capture_001.log", Stamp + "001] TX > end");
        var files = SavedLogSource.Inspect(new[] { path, next }, Token);
        using var run = new SavedLogAnalysis(new(files, new(false, false), new AnalysisStorage(_dir)));
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            run.Build([new() { Keyword = "OK", UseForEvent = true }], null,
                p => { if (p.Rows > 80_000) stop.Cancel(); }, stop.Token));
        Assert.False(run.Complete);
        Assert.InRange(run.Source.Rows, 80001, 139999);
        Assert.Equal(1, run.Source.FileRow("capture.log", 1));
        Assert.Equal(0, run.Source.FileRow("capture_001.log", 1));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.idx"));
        using var stopExport = new CancellationTokenSource();
        string target = Path.Combine(_dir, "subset.log");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.ExportAsync(target, null, _ => stopExport.Cancel(), stopExport.Token));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
        Assert.Equal(140000, File.ReadLines(path).Count());
    }

    [Fact]
    public async Task StalledReaderReleasesWindowButOwnsItsFilesUntilItStops()
    {
        var queue = new AnalysisWorkQueue();
        var lease = await queue.EnterAsync(Token);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = AnalysisWorkQueue.CloseAsync(running.Task, () => released.SetResult(), () => lease,
            e => released.SetException(e), TimeSpan.FromMilliseconds(25));
        await close.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.False(released.Task.IsCompleted);
        using var next = await queue.EnterAsync(Token).WaitAsync(TimeSpan.FromSeconds(2), Token);
        next.Detach();
        using var canceled = new CancellationTokenSource();
        var waiting = queue.EnterAsync(canceled.Token);
        Assert.False(waiting.IsCompleted);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        lease.Dispose();
        running.SetResult();
        await released.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
        next.Dispose();
        using var again = await queue.EnterAsync(Token).WaitAsync(TimeSpan.FromSeconds(2), Token);
    }

    [Fact]
    public async Task SecondStalledCloseHandsOffWhenFirstDriverReturns()
    {
        var queue = new AnalysisWorkQueue();
        using var a = await queue.EnterAsync(Token);
        a.Detach();
        using var b = await queue.EnterAsync(Token);
        b.Detach();
        var third = queue.EnterAsync(Token);
        Assert.False(third.IsCompleted);
        a.Dispose();
        using var c = await third.WaitAsync(TimeSpan.FromSeconds(2), Token);
        b.Dispose();
        var fourth = queue.EnterAsync(Token);
        Assert.False(fourth.IsCompleted);
        c.Dispose();
        using var d = await fourth.WaitAsync(TimeSpan.FromSeconds(2), Token);
    }

    [Fact]
    public void WithinResultsUsesOrderedDiskGroupsAcrossSparseAndDenseRegions()
    {
        var path = Path.Combine(_dir, "dense.log");
        File.WriteAllLines(path, Enumerable.Range(1, 100000).Select(i =>
            Stamp + "001] RX < " + (i % 3 == 0 ? "A" : "B") + (i < 20_000 || i > 75_000 ? " OK" : "")));
        using var run = Open([path]);
        using var ok = run.Search("OK", false, null, _ => { }, Token);
        using var a = run.Search("A", true, ok, _ => { }, Token);
        var expected = Enumerable.Range(1, 100000).Where(i => i % 3 == 0 && (i < 20_000 || i > 75_000))
            .Select(i => (long)i).ToArray();
        Assert.Equal(expected, a.Page(0, 100000));
        var lookup = new MatchedRows.Membership(a);
        foreach (long id in new[] { 90000, 3, 40000, 99999, 1, 3, 4, 8191, 8193, 8194 })
            Assert.Equal(a.Contains(id), lookup.Contains(id));
    }

    [Fact]
    public void MembershipNeverReadsPastLastBufferedGroup()
    {
        using var hits = new MatchedRows();
        for (int i = 0; i < 128; i++) hits.Add(i * 64 + 1);
        hits.Finish();
        var lookup = new MatchedRows.Membership(hits);
        for (int row = 1; row <= 8400; row++)
            Assert.Equal(row <= 8192 && row % 64 == 1, lookup.Contains(row));
        Assert.True(lookup.Contains(1));
    }

    [Fact]
    public void FourDigitRotationsCanBeSelectedWithoutTheEarlierFiles()
    {
        var request = FileOf("sensor_1000.log", Stamp + "001] TX > " + Request);
        var reply = FileOf("sensor_1001.log", Stamp + "012] RX < " + Reply);
        using var run = Open([reply, request], kind: ProtocolKind.ModbusRtu);
        Assert.True(run.Source.Files[1].Continues);
        Assert.Equal(1, run.Packets!.Replies);
    }

    [Fact]
    public void NumericBaseNamesPreserveRotationsAndSeparateIndependentDates()
    {
        var first = FileOf("sensor_20261201.log", Stamp + "001] TX > " + Request);
        var part = FileOf("sensor_20261201_001.log", Stamp + "017] RX < " + Reply);
        var other = FileOf("sensor_20261202.log", Stamp + "030] RX < " + Reply);
        using var run = Open([other, part, first], kind: ProtocolKind.ModbusRtu);
        Assert.Equal(new[] { first, part, other }, run.Source.Files.Select(f => f.Path));
        Assert.True(run.Source.Files[1].Continues);
        Assert.False(run.Source.Files[2].Continues);
        Assert.Equal(1, run.Packets!.Replies);
        Assert.Equal(0, run.PreviousTx(3));
    }

    public void Dispose() => Directory.Delete(_dir, true);
}

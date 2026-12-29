using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermSnapshotTransferTests(ITestOutputHelper output)
{
    [Fact]
    public async Task OnePreparedChunkWaitsForTheConsumerAndNeverOverwritesTheNextChunk()
    {
        var log = new LogViewModel(100);
        log.AddRange(new[] { LogLine.Rx(new string('한', 1024) + "🙂"), LogLine.Mark("end") });
        var expected = log.GetXtermTextSnapshot();
        var snapshot = log.CaptureXtermSnapshot();
        using var buffer = new XtermRestoreBuffer(127);
        var token = TestContext.Current.CancellationToken;
        await using var reader = new XtermRestoreReader(snapshot.WriteChunks(buffer, token), token);
        reader.Prepare();
        var text = new System.Text.StringBuilder();
        while (await reader.ReadAsync() is int length)
        {
            Assert.Equal(length, buffer.Length);
            text.Append(buffer.ToString());
            reader.Prepare();
            reader.Prepare();
            await Task.Yield();
        }
        Assert.Equal(expected, text.ToString());
    }

    [Fact]
    public async Task InterruptedTransferWaitsForPendingWriterBeforeReturningTheBuffer()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var token = TestContext.Current.CancellationToken;
        IEnumerable<int> Block()
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5), token)) throw new TimeoutException();
            finished.SetResult();
            yield return 0;
        }
        var reader = new XtermRestoreReader(Block(), token);
        reader.Prepare();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var dispose = reader.DisposeAsync().AsTask();
        try { Assert.False(dispose.IsCompleted); }
        finally { release.Set(); }
        await dispose;
        Assert.True(finished.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task CancellationStopsAStartedLargeRowBeforeItsNextSlice()
    {
        var log = new LogViewModel(100);
        log.AddRange(new[] { LogLine.Rx(new string('x', 10000)) });
        using var buffer = new XtermRestoreBuffer(256);
        using var cancel = new CancellationTokenSource();
        var snapshot = log.CaptureXtermSnapshot();
        await using var reader = new XtermRestoreReader(snapshot.WriteChunks(buffer, cancel.Token), cancel.Token);
        Assert.Equal(256, await reader.ReadAsync());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await reader.ReadAsync(); });
    }

    [Fact]
    public void MeasuringFrozenHistoryNeedsNoSecondEnumeration()
    {
        var log = new LogViewModel(100_000);
        var page = Enumerable.Repeat(LogLine.Rx("sample"), 1000).ToArray();
        for (var i = 0; i < 100; i++) log.AddStream(page, omitDelta: true);
        var expected = log.GetXtermTextSnapshot().Length;
        var snapshot = log.CaptureXtermSnapshot();
        log.Clear();
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(expected, snapshot.Measure(token));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var total = 0;
        for (var i = 0; i < 16; i++) total += snapshot.Measure(token);
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Measure 100k x 16: {elapsed.TotalMicroseconds:F1} us, {allocated} bytes.");
        Assert.Equal(expected * 16, total);
        Assert.InRange(allocated, 0, 128);
        // The isolated performance run must stay well below a single UI frame
        // for all 16 reads together. Shared CI runs check only correctness.
        if (Environment.GetEnvironmentVariable("SERIAL_RESTORE_PERF") == "1")
            Assert.True(elapsed.TotalMilliseconds < 10, "Re-reading the size scanned the frozen history.");
    }

    [Fact]
    public void FrozenLengthIncludesIdentityTagsAndLateChangesAfterRollover()
    {
        var log = new LogViewModel(1025);
        log.SetHighlightRules(new[] { new HighlightRule { Keyword = "FAULT", ForegroundColor = "Red" } });
        var timestamps = new[] { DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(-1),
            DateTimeOffset.FromUnixTimeMilliseconds(-1000000000000), DateTimeOffset.Now };
        for (var i = 0; i < 12; i++)
        {
            var rows = Enumerable.Range(0, 901).Select(j =>
                LogLine.Rx("sample 한글", timestamp: timestamps[j % timestamps.Length])).ToArray();
            log.AddStream(rows, omitDelta: i % 2 == 0);
            log.AddRange(new[] { LogLine.Rx("FA", isPartialRxSegment: true), LogLine.Tx("echo"),
                LogLine.Rx("UL", isPartialRxSegment: true) });
            var expected = log.GetXtermTextSnapshot();
            var snapshot = log.CaptureXtermSnapshot();
            log.AddRange(new[] { LogLine.Rx("T") });
            Assert.Equal(expected.Length, snapshot.Measure(TestContext.Current.CancellationToken));
            Assert.Equal(expected, string.Concat(snapshot.Chunks(1024)));
            Assert.Equal(log.GetXtermTextSnapshot().Length, log.CaptureXtermSnapshot().Measure(TestContext.Current.CancellationToken));
        }
        log.SetCapacity(100);
        log.RefreshVisibleFormatting();
        Assert.Equal(log.GetXtermTextSnapshot().Length, log.CaptureXtermSnapshot().Measure(TestContext.Current.CancellationToken));
        log.Clear();
        Assert.Equal(0, log.CaptureXtermSnapshot().Measure(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FullRestoreSharesHistoryButFreezesLiveColorAndPartialChanges()
    {
        var log = new LogViewModel(100_000);
        log.SetHighlightRules(new[] { new HighlightRule { Keyword = "FAULT", ForegroundColor = "Red" } });
        var rows = Enumerable.Repeat(LogLine.Rx("sample"), 1000).ToArray();
        for (var i = 0; i < 100; i++) log.AddRange(rows);
        log.AddRange(new[] { LogLine.Rx("FA", isPartialRxSegment: true), LogLine.Tx("echo"),
            LogLine.Rx("UL", isPartialRxSegment: true) });
        var text = log.GetXtermTextSnapshot();
        _ = log.CaptureXtermSnapshot();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = log.CaptureXtermSnapshot();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Restore snapshot, {log.CurrentVisibleLineCount} rows: {allocated} bytes.");
        log.AddRange(new[] { LogLine.Rx("T") });
        Assert.Contains("\x1b[31m", log.GetXtermTextSnapshot());
        log.AddRange(rows);
        log.SetCapacity(100);
        log.Clear();
        Assert.Equal(text.Length, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(text, string.Concat(snapshot.Chunks(4096)));
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Fact]
    public void OneOpenRxDoesNotForceCopyingEverySubsequentTransmitPage()
    {
        var log = new LogViewModel(50000);
        log.AddRange(new[] { LogLine.Rx("partial", isPartialRxSegment: true) });
        var tx = Enumerable.Repeat(LogLine.Tx("sent"), 1000).ToArray();
        for (int i = 0; i < 40; i++) log.AddRange(tx);
        var expected = log.GetXtermTextSnapshot();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = log.CaptureXtermSnapshot();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        log.AddRange(new[] { LogLine.Rx("later") });
        log.Clear();
        Assert.Equal(expected, string.Concat(snapshot.Chunks(65536)));
        Assert.InRange(allocated, 0, 64 * 1024);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => snapshot.Measure(canceled.Token));
    }

    [Fact]
    public void SnapshotTransferReusesOneBufferAcrossPagesAndTransportBoundaries()
    {
        var model = new LogViewModel(5000);
        model.AddRange(Enumerable.Range(0, 5000)
            .Select(i => LogLine.Rx($"한글 😀 sample {i:D6} " + new string('x', 60))).ToArray());
        var expected = model.GetXtermTextSnapshot();
        using var buffer = new XtermRestoreBuffer(256 * 1024);
        int Transfer()
        {
            var snapshot = model.CaptureXtermSnapshot();
            var length = 0;
            foreach (var count in snapshot.WriteChunks(buffer))
            {
                if (!expected.AsSpan(length, count).SequenceEqual(buffer.Characters[..count]))
                    throw new InvalidOperationException("Snapshot changed");
                length += count;
            }
            return length;
        }
        Assert.Equal(expected.Length, Transfer());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = Transfer();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected.Length, actual);
        Assert.InRange(allocated, 0, 256 * 1024);
    }

    [Fact]
    public void EmptyStartupSnapshotStillHasOneCommitBoundary()
    {
        // ReplaceXtermLogAsync commits each yielded chunk. Returning no chunks
        // left the WebView navigation state busy even after live RX arrived.
        var snapshot = new LogViewModel(100).CaptureXtermSnapshot();
        Assert.Equal(0, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(string.Empty, Assert.Single(snapshot.Chunks(256 * 1024)));
    }

    [Fact]
    public void NonemptySnapshotsKeepTheirBoundedStreamingBoundaries()
    {
        var model = new LogViewModel(100);
        model.AddRange([LogLine.Rx(new string('x', 256 * 1024 + 40))]);
        var text = model.GetXtermTextSnapshot();
        var snapshot = model.CaptureXtermSnapshot();
        model.Clear();
        var chunks = snapshot.Chunks(256 * 1024).ToArray();

        Assert.Equal(text.Length, snapshot.Measure(TestContext.Current.CancellationToken));
        Assert.Equal(2, chunks.Length);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, 256 * 1024));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void FrozenRowsPreserveUnicodeAndPartialEndingsWhileLiveRxAdvances()
    {
        var model = new LogViewModel(100);
        model.AddRange([LogLine.Tx("hello"), LogLine.Rx(string.Concat(Enumerable.Repeat("🙂한", 200)),
            isPartialRxSegment: true, timestamp: DateTimeOffset.UnixEpoch.AddDays(-1))]);
        var text = model.GetXtermTextSnapshot();
        var frozen = model.CaptureXtermSnapshot();
        model.AddRange([LogLine.Rx("later")]);
        Assert.Equal(text.Length, frozen.Measure(TestContext.Current.CancellationToken));
        foreach (var limit in new[] { 64, 65, 66, 256 })
        {
            var chunks = frozen.Chunks(limit).ToArray();
            Assert.All(chunks, chunk =>
            {
                Assert.InRange(chunk.Length, 1, limit);
                Assert.False(char.IsHighSurrogate(chunk[^1]));
                Assert.False(char.IsLowSurrogate(chunk[0]));
            });
            Assert.Equal(text, string.Concat(chunks));
        }
    }
}

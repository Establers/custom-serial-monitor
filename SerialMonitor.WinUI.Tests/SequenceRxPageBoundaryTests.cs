using System.Diagnostics;
using System.Text;
using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SequenceRxPageBoundaryTests
{
    [Fact]
    public async Task TruncatedNextPagePreservesCurrentDataAndHistoryAndAllowsReload()
    {
        await WithResult(new string('A', SequenceRunStore.RxPageSize) + "READY", async model =>
        {
            var first = model.RxBytes;
            var path = Path.Combine(model.SelectedRunDirectory!, "rx-000000.bin");
            var original = await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path, first);
            await model.LoadDetailAsync(nextRx: true);
            await model.LoadDetailAsync(nextRx: true);
            Assert.NotEmpty(model.Error);
            Assert.False(model.CanNextRx);
            Assert.False(model.CanPreviousRx);
            Assert.Same(first, model.RxBytes);
            Assert.Equal(0, model.RxStart);
            await File.WriteAllBytesAsync(path, original);
            await model.LoadDetailAsync();
            Assert.True(model.CanNextRx);
            await model.LoadDetailAsync(nextRx: true);
            Assert.Equal("READY", Encoding.UTF8.GetString(model.RxBytes));
        });
    }

    [Theory]
    [InlineData("Terminal", -1)]
    [InlineData("Hex", -1)]
    [InlineData("Terminal", 5)]
    public void InvalidMatchCannotBreakRedrawingARecording(string mode, int length)
    {
        var at = DateTimeOffset.Now;
        var step = new SequenceStepResult(1, 1, 1, 1, "", "", "not_requested", "matched", "READY", "text", 0,
            at, at, null, 0, 8, 8, length < 0 ? 2 : long.MaxValue, length, null, StepKind: "RxCheck", TxMode: mode);
        var rows = SequenceTimelineFormatter.Format(step, [new(0, "OK READY"u8.ToArray(), at)], Encoding.UTF8);
        var parts = Assert.Single(rows).Parts;
        Assert.DoesNotContain(parts, p => p.Matched);
        Assert.Equal(mode == "Hex" ? "4F 4B 20 52 45 41 44 59 " : "OK READY", string.Concat(parts.Select(p => p.Text)));
    }

    [Fact]
    public void BinaryNewlinesDoNotSplitHexFrames()
    {
        var at = DateTimeOffset.Now;
        var step = new SequenceStepResult(1, 1, 1, 1, "", "", "not_requested", "matched", "0A", "hex", 0,
            at, at, null, 0, 1024, 1024, 0, 1, null, StepKind: "RxCheck", TxMode: "Hex");
        var bytes = Enumerable.Repeat((byte)10, 1024).ToArray();
        var page = SequenceTimelineFormatter.LimitDisplayPage(step, [new(0, bytes, at)]);
        Assert.Equal(bytes, Assert.Single(page).Bytes);
    }

    [Theory]
    [InlineData("\n", RxLineEndingMode.Auto)]
    [InlineData("\r", RxLineEndingMode.Cr)]
    [InlineData("\r\n", RxLineEndingMode.Crlf)]
    public async Task DenseTerminalPagesKeepEveryRowAndSupportReverseNavigation(string ending, RxLineEndingMode mode)
    {
        var rows = Enumerable.Range(0, 1200).Select(i => i % 2 == 0 ? "" : $"값{i}").ToArray();
        var payload = string.Join(ending, rows) + ending;
        await WithResult(payload, async model =>
        {
            var seen = new List<string>();
            var offsets = new Stack<long>();
            var bytes = new List<byte>();
            while (true)
            {
                Assert.Equal(bytes.Count, model.RxStart);
                var page = Lines(model, new(LineEnding: mode));
                Assert.InRange(page.Length, 1, 512);
                seen.AddRange(page);
                bytes.AddRange(model.RxBytes);
                if (!model.CanNextRx) break;
                offsets.Push(model.RxStart);
                await model.LoadDetailAsync(nextRx: true);
            }
            Assert.Equal(rows, seen);
            Assert.Equal(Encoding.UTF8.GetBytes(payload), bytes);
            while (offsets.TryPop(out var offset))
            {
                await model.LoadDetailAsync(previousRx: true);
                Assert.Equal(offset, model.RxStart);
            }
            Assert.False(model.CanPreviousRx);
        });
    }

    [Theory]
    [InlineData(RxLineEndingMode.Auto)]
    [InlineData(RxLineEndingMode.Crlf)]
    public async Task CrLfAcrossStoredRxPagesDoesNotAddAnEmptyRowWhenNavigating(RxLineEndingMode mode)
    {
        var payload = new string('A', SequenceRunStore.RxPageSize - 1) + "\r\nREADY\r\n";
        await WithResult(payload, async model =>
        {
            var options = new SequenceLogDisplayOptions(LineEnding: mode);
            var first = Lines(model, options);
            Assert.Equal(SequenceRunStore.RxPageSize, model.RxBytes.Length);
            Assert.Equal(new string('A', SequenceRunStore.RxPageSize - 1), Assert.Single(first));

            await model.LoadDetailAsync(nextRx: true);
            Assert.Equal(SequenceRunStore.RxPageSize, model.RxStart);
            Assert.Equal("READY", Assert.Single(Lines(model, options)));

            await model.LoadDetailAsync(previousRx: true);
            Assert.Equal(0, model.RxStart);
            Assert.Equal(first, Lines(model, options));
            await model.LoadDetailAsync(nextRx: true);
            Assert.Equal("READY", Assert.Single(Lines(model, options)));
        });
    }

    [Theory]
    [InlineData(RxLineEndingMode.Auto)]
    [InlineData(RxLineEndingMode.Crlf)]
    public async Task ARealEmptyLineAcrossCrLfPagesIsPreservedExactlyOnce(RxLineEndingMode mode)
    {
        var payload = new string('A', SequenceRunStore.RxPageSize - 3) + "\r\n\r\nREADY\r\n";
        await WithResult(payload, async model =>
        {
            var options = new SequenceLogDisplayOptions(LineEnding: mode);
            var first = Lines(model, options);
            await model.LoadDetailAsync(nextRx: true);
            var second = Lines(model, options);
            Assert.Single(first.Concat(second).Where(text => text.Length == 0));
            Assert.Equal("READY", second[^1]);
            Assert.DoesNotContain(second, text => text.StartsWith('\n'));
        });
    }

    [Theory]
    [InlineData(RxLineEndingMode.Auto, "\n")]
    [InlineData(RxLineEndingMode.Cr, "\r")]
    [InlineData(RxLineEndingMode.Lf, "\n")]
    [InlineData(RxLineEndingMode.Crlf, "\r\n")]
    public async Task ALineTerminatorOnTheNextPageDoesNotRepeatTheAlreadyShownTail(RxLineEndingMode mode, string ending)
    {
        var payload = new string('A', SequenceRunStore.RxPageSize) + ending + "READY" + ending;
        await WithResult(payload, async model =>
        {
            await model.LoadDetailAsync(nextRx: true);
            Assert.Equal("READY", Assert.Single(Lines(model, new(LineEnding: mode))));
        });
    }

    [Fact]
    public async Task SplitUtf8CharactersAndLineEndingsBothSurvivePageNavigation()
    {
        var payload = new string('A', SequenceRunStore.RxPageSize - 1) + "준비\r\nREADY\r\n";
        await WithResult(payload, async model =>
        {
            await model.LoadDetailAsync(nextRx: true);
            Assert.NotEmpty(model.RxDecoderPrefix);
            foreach (var mode in new[] { RxLineEndingMode.Auto, RxLineEndingMode.Crlf })
                Assert.Equal(new[] { "준비", "READY" }, Lines(model, new(LineEnding: mode)));
            await model.LoadDetailAsync(previousRx: true);
            Assert.Empty(model.RxDecoderPrefix);
            await model.LoadDetailAsync(nextRx: true);
            Assert.Equal(new[] { "준비", "READY" }, Lines(model, new()));
        });
    }

    [Fact]
    public void CarriedCrThatIsNotFollowedByLfRetainsItsTextAndMatchHighlight()
    {
        var at = DateTimeOffset.Now;
        var step = new SequenceStepResult(1, 1, 1, 1, "", "", "not_requested", "matched", "\r", "text", 0,
            at, at, null, 0, 9, 9, 1, 1, null, StepKind: "RxCheck", TxMode: "Terminal");
        var continuation = new SequenceRxPageContinuation().Advance([new(0, "A\r"u8.ToArray(), at)]);
        var rows = SequenceTimelineFormatter.Format(step, [new(2, "READY\r\n"u8.ToArray(), at)], Encoding.UTF8,
            options: new(LineEnding: RxLineEndingMode.Crlf), continuation: continuation);
        var parts = Assert.Single(rows).Parts;
        Assert.Equal("\rREADY", string.Concat(parts.Select(part => part.Text)));
        Assert.Equal("\r", Assert.Single(parts.Where(part => part.Matched)).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewConnectionOrOffsetGapDoesNotInheritCrFromThePreviousPage(bool reconnect)
    {
        var at = DateTimeOffset.Now;
        var step = new SequenceStepResult(1, 1, 1, 1, "", "", "not_requested", "not_matched", "READY", "text", 0,
            at, at, null, 0, 20, 20, null, 0, null, StepKind: "RxCheck", TxMode: "Terminal");
        var continuation = new SequenceRxPageContinuation().Advance([new(0, "A\r"u8.ToArray(), at, Generation: 1)]);
        var rows = SequenceTimelineFormatter.Format(step,
            [new(reconnect ? 2 : 5, "\nREADY\n"u8.ToArray(), at, Generation: reconnect ? 2 : 1)], Encoding.UTF8,
            continuation: continuation);
        Assert.Equal(new[] { "", "READY" }, rows.Select(row => string.Concat(row.Parts.Select(part => part.Text))));
    }

    private static string[] Lines(SequenceResultsViewModel model, SequenceLogDisplayOptions options) =>
        SequenceTimelineFormatter.Format(model.SelectedStep!, model.RxSlices, model.RxEncoding,
            model.RxDecoderPrefix, options, model.RxPageContinuation).Where(row => row.Direction == "RX")
            .Select(row => string.Concat(row.Parts.Select(part => part.Text))).ToArray();

    private static async Task WithResult(string payload, Func<SequenceResultsViewModel, Task> verify)
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(SequenceRxPageBoundaryTests), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SequenceRunStore(root);
            var step = new SequenceRunStep(1, "READY", "Terminal", "None", 0, new("text", "READY"), "", "RxCheck");
            SequenceRunSummary summary;
            await using (var session = await SequenceRunSession.StartAsync(store,
                new("Page boundary", 1, "MOCK", "Utf8", [step]), Encoding.UTF8, default))
            {
                await session.BeginAsync(step, 1, 1, 1, default);
                session.Offer(1, Encoding.UTF8.GetBytes(payload), Stopwatch.GetTimestamp());
                await session.CheckFullWindowAsync(default);
                await session.EndStepAsync(default);
                await session.FinishAsync("completed");
                summary = session.Summary;
            }
            using var model = new SequenceResultsViewModel(store) { SelectedRun = summary };
            await model.RefreshAsync();
            await model.LoadDetailAsync();
            await verify(model);
            Assert.Empty(model.Error);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}

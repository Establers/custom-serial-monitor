using System.Diagnostics;
using System.Text;
using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SequenceObservedRunnerTests
{
    [Fact]
    public async Task PausedTxDelayExcludesManualReplyAndPostMatchDelayCanPauseOnLastStep()
    {
        var root = Directory.CreateTempSubdirectory();
        var store = new SequenceRunStore(root.FullName);
        var sequence = new CommandSequence { Name = "Pause", Steps = [
            new() { CommandText = "query", DelayAfterMs = 250 },
            new() { Kind = CommandSequenceStepKind.RxCheck, CommandText = "OK", DelayAfterMs = 7_200_000, DelayAfterMatchMs = 250 }] };
        var definition = new SequenceRunDefinition(sequence.Name, 1, "MOCK", "Utf8", [
            new(1, "query", "Terminal", "None", 250, null, ""),
            new(2, "OK", "Terminal", "None", 7_200_000, new("text", "OK"), "", "RxCheck", 250)]);
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await using var session = await SequenceRunSession.StartAsync(store, definition, Encoding.UTF8, stop.Token);
            var control = new SequenceExecutionControl();
            var sent = new List<string>();
            var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = new CommandSequenceRunner().RunAsync(sequence, _ => Task.FromResult(true), (step, _) =>
            {
                sent.Add(step.CommandText);
                session.Offer(1, "O"u8.ToArray(), Stopwatch.GetTimestamp());
                return Task.FromResult(true);
            }, () => false, _ => { }, _ => { }, stop.Token, control,
                new SequenceRunObserver(session, definition, () => 1, phase =>
                {
                    if (phase.StartsWith("RX matched")) matched.TrySetResult();
                }));
            while (!control.Remaining.HasValue) await Task.Delay(1, stop.Token);
            control.Pause();
            session.Offer(1, "OK"u8.ToArray(), Stopwatch.GetTimestamp());
            control.Resume();
            session.Offer(1, "K"u8.ToArray(), Stopwatch.GetTimestamp());
            while (!(control.Remaining > TimeSpan.FromHours(1))) await Task.Delay(1, stop.Token);
            Assert.False(matched.Task.IsCompleted);
            session.Offer(1, "OK"u8.ToArray(), Stopwatch.GetTimestamp());
            await matched.Task.WaitAsync(stop.Token);
            while (!control.Remaining.HasValue) await Task.Delay(1, stop.Token);
            control.Pause();
            await Task.Delay(300, stop.Token);
            Assert.True(control.IsPaused);
            Assert.False(run.IsCompleted);
            control.Resume();
            await run.WaitAsync(stop.Token);
            await session.FinishAsync("completed");
            Assert.Equal(new[] { "query" }, sent);
            var row = (await store.ReadPageAsync(session.RunId)).Rows[1];
            Assert.Equal("matched", row.CheckStatus);
            Assert.Equal(2, row.MatchStart);
            Assert.Equal(4, session.Summary.RxBytes);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 100)]
    [InlineData(false, 7_200_000)]
    [InlineData(true, 7_200_000)]
    public async Task PostMatchDelayAppliesOnlyToAConfirmedReplyAndCanBeStopped(bool reply, int delay)
    {
        var root = Directory.CreateTempSubdirectory();
        var store = new SequenceRunStore(root.FullName);
        var window = reply ? 7_200_000 : 60;
        var sequence = new CommandSequence { Name = "Timing", Steps = [
            new() { CommandText = "query", DelayAfterMs = 0 },
            new() { Kind = CommandSequenceStepKind.RxCheck, CommandText = "OK", DelayAfterMs = window, DelayAfterMatchMs = delay },
            new() { CommandText = "next", DelayAfterMs = 0 }] };
        var definition = new SequenceRunDefinition(sequence.Name, 1, "MOCK", "Utf8", [
            new(1, "query", "Terminal", "None", 0, null, ""),
            new(2, "OK", "Terminal", "None", window, new("text", "OK"), "", "RxCheck", delay),
            new(3, "next", "Terminal", "None", 0, null, "")]);
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var session = await SequenceRunSession.StartAsync(store, definition, Encoding.UTF8, stop.Token);
            var sent = new List<string>();
            var cancelDelay = reply && delay == 7_200_000;
            var delayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = new SequenceRunObserver(session, definition, () => 1, phase =>
            {
                if (phase.StartsWith("RX matched")) delayStarted.TrySetResult();
            });
            var run = new CommandSequenceRunner().RunAsync(sequence, _ => Task.FromResult(true), (step, _) =>
            {
                sent.Add(step.CommandText);
                if (reply && step.CommandText == "query") session.Offer(1, "OK"u8.ToArray(), Stopwatch.GetTimestamp());
                return Task.FromResult(true);
            }, () => false, _ => { }, _ => { }, stop.Token, observer: observer);
            if (cancelDelay)
            {
                await delayStarted.Task.WaitAsync(stop.Token);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Equal(new[] { "query" }, sent);
            }
            else
            {
                await run;
                Assert.Equal(new[] { "query", "next" }, sent);
            }
            await session.FinishAsync(cancelDelay ? "canceled" : "completed");
            var row = (await store.ReadPageAsync(session.RunId)).Rows[1];
            Assert.Equal(reply ? "matched" : "not_matched", row.CheckStatus);
            Assert.Equal(cancelDelay ? "canceled" : "completed", row.StepState);
            Assert.Equal(reply && delay > 0, delayStarted.Task.IsCompleted);
            if (!cancelDelay)
                Assert.True((row.EndedAt - row.StartedAt).TotalMilliseconds >= (reply ? delay : window) - 15);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ActualRunnerRecordsMixedMatchTimeoutAndUncheckedStepsWithoutBranchingOrRetrying()
    {
        var root = Path.Combine(Path.GetTempPath(), "ObservedRunner", Guid.NewGuid().ToString("N"));
        var store = new SequenceRunStore(root);
        var sequence = new CommandSequence { Name = "Mixed", RepeatCount = 2, Steps =
        [
            new() { StepNumber = 1, CommandText = "A", DelayAfterMs = 0, ResponseCheck = new("hex", "AA ?? 00", 20) },
            new() { StepNumber = 2, CommandText = "B", DelayAfterMs = 0, ResponseCheck = new("text", "READY", 10) },
            new() { StepNumber = 3, CommandText = "C", DelayAfterMs = 0 },
            new() { StepNumber = 4, CommandText = "disabled", DelayAfterMs = 600000, IsEnabled = false }
        ] };
        var definition = new SequenceRunDefinition(sequence.Name, sequence.RepeatCount, "MOCK", "Utf8",
            sequence.Steps.Where(s => s.IsEnabled).Select(s => new SequenceRunStep(s.StepNumber, s.CommandText, "Terminal", "None", 0, s.ResponseCheck, "41")).ToArray());
        try
        {
            await using var session = await SequenceRunSession.StartAsync(store, definition, Encoding.UTF8, default);
            var sent = new List<string>();
            await new CommandSequenceRunner().RunAsync(sequence, _ => Task.FromResult(true),
                (step, _) =>
                {
                    sent.Add(step.CommandText);
                    if (step.CommandText == "A")
                    {
                        session.Offer(1, new byte[] { 0xAA }, Stopwatch.GetTimestamp());
                        session.Offer(1, new byte[] { 0x37, 0 }, Stopwatch.GetTimestamp());
                    }
                    return Task.FromResult(true);
                }, () => throw new Exception("A response miss must not invoke TX retry policy."),
                _ => { }, _ => { }, default, observer: new SequenceRunObserver(session, definition, () => 1));
            await session.FinishAsync("completed");
            Assert.Equal(new[] { "A", "B", "C", "A", "B", "C" }, sent);
            var rows = (await store.ReadPageAsync(session.RunId)).Rows;
            Assert.Equal(new[] { "matched", "not_matched", "not_requested", "matched", "not_matched", "not_requested" }, rows.Select(r => r.CheckStatus));
            Assert.Equal(2, session.Summary.CompletedRepeats);
            Assert.Equal(2, session.Summary.MissedRepeats);
            Assert.Equal(0, session.Summary.MatchedRepeats);
            Assert.Equal(6, session.Summary.Sent);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ObserverReadFailureStopsBeforeAnyFurtherTx()
    {
        var sequence = new CommandSequence { Name = "Fault", Steps = [new() { CommandText = "A", DelayAfterMs = 0 }, new() { CommandText = "B", DelayAfterMs = 0 }] };
        var sent = 0;
        await Assert.ThrowsAsync<IOException>(() => new CommandSequenceRunner().RunAsync(sequence,
            _ => Task.FromResult(true), (_, _) => { sent++; return Task.FromResult(true); }, () => false,
            _ => { }, _ => { }, default, observer: new BrokenObserver()));
        Assert.Equal(1, sent);
    }

    private sealed class BrokenObserver : ICommandSequenceObserver
    {
        public Task BeforeSendAsync(int position, CommandSequenceStep step, CancellationToken token) => Task.CompletedTask;
        public Task AfterSendAsync(bool sent, CancellationToken token) => Task.FromException(new IOException("Disk failure"));
        public Task AfterStepAsync(CancellationToken token) => Task.CompletedTask;
    }
}

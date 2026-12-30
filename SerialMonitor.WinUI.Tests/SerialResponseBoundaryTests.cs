using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialResponseBoundaryTests
{
    [Fact]
    public void AnEmptyPollBeforeTxCannotDisqualifyAnEntireFreshReply()
    {
        var state = new SerialResponseBoundary();
        var beforePoll = state.Version;
        Sample(state, 0, completed: false);
        Sample(state, 0, completed: true);
        int count = 64;
        Assert.Equal(0, state.BeginRead(beforePoll, ref count));
        Assert.Equal(64, count);
    }

    [Fact]
    public void OldWakeupDoesNotClearTheMeasuredPrefixOrDiscardTheFollowingFrame()
    {
        var state = new SerialResponseBoundary();
        var beforeWait = state.Version;
        Sample(state, 7, completed: false);
        Sample(state, 7, completed: true);
        int size = 64;
        Assert.NotEqual(0, state.BeginRead(beforeWait, ref size));
        Assert.Equal(7, size);
        state.FinishRead(3);
        size = 64;
        Assert.NotEqual(0, state.BeginRead(-1, ref size));
        Assert.Equal(4, size);
        state.FinishRead(4);
        size = 64;
        Assert.Equal(0, state.BeginRead(-1, ref size));
        Assert.Equal(64, size);
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(7u, false)]
    [InlineData(7u, true)]
    public async Task AnOutstandingReadCannotBeChargedAgainByTheCompletionSample(uint previous, bool replaceLease)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var state = new SerialResponseBoundary();
        state.Prepare(verification: false);
        Sample(state, previous, completed: false);
        int size = 7;
        Assert.Equal(previous != 0, state.BeginRead(-1, ref size) != 0);
        if (replaceLease)
        {
            state.End();
            state.Prepare(verification: true);
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        uint queued = 7;
        var sampling = Task.Run(() =>
        {
            lock (state)
            {
                entered.SetResult();
                Assert.True(state.WaitForRead(queued, token));
                state.Mark(queued, completed: true);
            }
        }, token);
        await entered.Task.WaitAsync(token);
        lock (state)
        {
            Assert.False(sampling.IsCompleted);
            queued = 0;
            state.FinishRead(size);
        }
        await sampling.WaitAsync(token);
        size = 64;
        Assert.Equal(0, state.BeginRead(-1, ref size));
        Assert.Equal(64, size);
    }

    [Fact]
    public void WaitingForAPrefixHonorsCancellationAndDoesNotPoisonTheNextSample()
    {
        var state = new SerialResponseBoundary();
        Sample(state, 7, completed: false);
        int count = 8;
        Assert.NotEqual(0, state.BeginRead(-1, ref count));
        lock (state)
        {
            Assert.False(state.WaitForRead(0, new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() => state.WaitForRead(7, new CancellationToken(true)));
        }
        state.FinishRead(0);
        Sample(state, 0, completed: true);
        Assert.Equal(0, state.BeginRead(-1, ref count));
    }

    [Fact]
    public void InlineReplyAfterTheOsSignalSurvivesADelayedWriter()
    {
        var state = new SerialResponseBoundary();
        using var done = new ManualResetEvent(false);
        var clock = new Win32SerialIo.WriteClock();
        Sample(state, 0, completed: false);
        clock.BeginPart();
        done.Set();
        long first = clock.BeginRead(done);
        int size = 64;
        Assert.Equal(0, state.BeginRead(-1, ref size));
        clock.CompletedInline();
        Sample(state, 0, completed: true);
        clock.Confirm(noFlowControl: true);
        Assert.True(first > state.CompletionBoundary(clock.ConfirmedAt, inlineWithoutFlow: true));
        Assert.True(first <= state.CompletionBoundary(clock.ConfirmedAt, inlineWithoutFlow: false));
    }

    private static void Sample(SerialResponseBoundary state, uint count, bool completed)
    {
        lock (state)
        {
            Assert.False(state.WaitForRead(count, TestContext.Current.CancellationToken));
            state.Mark(count, completed);
        }
    }
}

using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class BackgroundErrorDispatchTests
{
    [Fact]
    public async Task RejectedReconnectCanBeScheduledOnTheNextFaultNotice()
    {
        var dispatcher = new DeferredDispatcher { Reject = true };
        var (model, _) = Create(dispatcher);
        await using var serial = new SerialService();
        await using var bridge = new SerialBridgeService();
        Set(serial, "_connectionState", SerialConnectionState.Faulted);
        Set(model, "_serialService", serial);
        Set(model, "_bridgeService", bridge);
        Set(model, "_lastSuccessfulSerialSettings", new SerialSettings { PortName = "test" });
        Set(model, "_currentUiSettings", new UiSettings { AutoReconnectEnabled = true });
        Set(model, "_autoReconnectArmed", 1);
        var notify = typeof(MainViewModel).GetMethod("OnSerialStatusChanged", Flags)!.CreateDelegate<EventHandler>(model);
        notify(serial, EventArgs.Empty);
        Assert.Empty(dispatcher.Pending);
        dispatcher.Reject = false;
        notify(serial, EventArgs.Empty);
        notify(serial, EventArgs.Empty);
        Assert.Single(dispatcher.Pending);
    }

    [Fact]
    public void DetachedDispatcherDoesNotBlockTheNextIndependentSequenceTrigger()
    {
        var dispatcher = new DeferredDispatcher { Reject = true, Throws = true };
        var (model, _) = Create(dispatcher);
        Set(model, "_triggeredSequenceGate", new SinglePendingGate());
        var queue = typeof(MainViewModel).GetMethod("QueueTriggeredSequence", Flags)!.CreateDelegate<Action<DetectedEvent>>(model);
        queue(new(DateTimeOffset.Now, "first", "a", LogDirection.Rx, "a", triggerSequenceName: "A"));
        Assert.Empty(dispatcher.Pending);
        dispatcher.Reject = false;
        queue(new(DateTimeOffset.Now, "second", "b", LogDirection.Rx, "b", triggerSequenceName: "B"));
        Assert.Single(dispatcher.Pending);
    }

    [Fact]
    public void BlockedDispatcherRetainsOnlyOneRefreshAndTheLatestErrorPerSource()
    {
        var dispatcher = new DeferredDispatcher();
        var (model, report) = Create(dispatcher);
        report(this, "Storage unavailable");
        var source = new object();
        for (int i = 1; i <= 10_000; i++) report(source, $"RX gap {i}");
        Assert.Single(dispatcher.Pending);
        var errors = (string[])typeof(MainViewModel)
            .GetMethod("GetActiveBackgroundHealthErrors", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, null)!;
        Assert.Equal(2, errors.Length);
        Assert.Contains(errors, value => value.Contains("Storage unavailable", StringComparison.Ordinal));
        Assert.Contains(errors, value => value.Contains("RX gap 10000", StringComparison.Ordinal));

        var displayed = new List<string>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(model.StatusText)) return;
            displayed.Add(model.StatusText);
            throw new ObjectDisposedException("Detached status view");
        };
        dispatcher.DrainOne();
        Assert.Equal("RX gap 10000", displayed[0]);
        Assert.Equal(1, model.StatusChangedThreadMarshalErrorCount);
        report(source, "Next error");
        Assert.Single(dispatcher.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectingOnePostCannotEraseAnErrorThatArrivedDuringSubmission(bool throws)
    {
        var token = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new DeferredDispatcher { Reject = true, Throws = throws };
        dispatcher.BeforeRejection = () =>
        {
            dispatcher.Reject = false;
            entered.TrySetResult();
            release.Wait(token);
        };
        var (model, report) = Create(dispatcher);
        var submitting = Task.Run(() => report(this, "First"), token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            report(new object(), "Second");
        }
        finally { release.Set(); }
        await submitting.WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Single(dispatcher.Pending);
        Assert.Equal(1, model.StatusChangedThreadMarshalErrorCount);
        var displayed = new List<string>();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(model.StatusText)) return;
            displayed.Add(model.StatusText);
            throw new ObjectDisposedException("Detached view");
        };
        dispatcher.DrainOne();
        Assert.Equal("Second", displayed[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARejectedOrClosedDispatcherDoesNotBreakTheProducerOrPreventTheNextRequest(bool throws)
    {
        var dispatcher = new DeferredDispatcher { Reject = true, Throws = throws };
        var (model, report) = Create(dispatcher);
        report(this, "First error");
        Assert.Empty(dispatcher.Pending);
        Assert.Equal(1, model.StatusChangedThreadMarshalErrorCount);
        dispatcher.Reject = false;
        report(this, "Second error");
        Assert.Single(dispatcher.Pending);
    }

    [Fact]
    public void CommandNotificationsSurviveADetachedSubscriberAndARejectedStateQuery()
    {
        var command = new AsyncRelayCommand(() => Task.CompletedTask,
            () => throw new ObjectDisposedException("Closed tab"));
        var notified = 0;
        command.CanExecuteChanged += (_, _) => throw new ObjectDisposedException("Detached control");
        command.CanExecuteChanged += (_, _) => notified++;
        command.NotifyCanExecuteChanged();
        Assert.Equal(1, notified);
        Assert.False(command.CanExecute(null));
    }

    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Set(object target, string field, object value) =>
        target.GetType().GetField(field, Flags)!.SetValue(target, value);

    private static (MainViewModel, EventHandler<string>) Create(DeferredDispatcher dispatcher)
    {
        // Exercise the actual background event handler without creating a native window.
        var type = typeof(MainViewModel);
        var model = (MainViewModel)RuntimeHelpers.GetUninitializedObject(type);
        Set(model, "_dispatcherQueue", dispatcher);
        Set(model, "_backgroundHealthErrorGate", new object());
        Set(model, "_activeBackgroundHealthErrors", new Dictionary<string, string>());
        return (model, type.GetMethod("OnBackgroundError", Flags)!.CreateDelegate<EventHandler<string>>(model));
    }

    private sealed class DeferredDispatcher : IUiThreadDispatcher
    {
        public bool HasThreadAccess { get; private set; }
        internal readonly Queue<Action> Pending = new();
        internal bool Reject, Throws;
        internal Action? BeforeRejection;
        public bool TryEnqueue(Action action)
        {
            if (Reject)
            {
                BeforeRejection?.Invoke();
                if (Throws) throw new ObjectDisposedException("Dispatcher");
                return false;
            }
            Pending.Enqueue(action);
            return true;
        }
        internal void DrainOne()
        {
            HasThreadAccess = true;
            try { Pending.Dequeue()(); }
            finally { HasThreadAccess = false; }
        }
        public DispatcherQueueTimer CreateTimer() => throw new NotSupportedException();
    }
}

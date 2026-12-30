using System.Text.Json;

namespace SerialMonitor.Core.Automation;

// Cancel only work that has not started on the UI thread. Once an operation
// begins, its result must be observed: reserve/send may already have committed.
public static class AutomationDispatch
{
    // Only post-operation notifications have this deadline. Never abandon
    // an in-flight TX or a control mutation whose outcome is still unknown.
    internal static async Task<object> NotifyAsync(IAutomationDevice device, string operation,
        JsonElement args, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        // A late release still owns the real reservation. Let it execute, while
        // bounding our wait; never pretend the GUI has already released TX.
        var pending = device.InvokeAsync(operation, args, operation == "release" ? CancellationToken.None : deadline.Token);
        try { return await pending.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AutomationException("gui_timeout", "GUI " + operation + " notification timed out. Already started TX is not replayed.");
        }
        finally
        {
            if (!pending.IsCompletedSuccessfully)
                _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public static async Task<object> InvokeAsync(bool hasThreadAccess, Func<Action, bool> enqueue,
        Func<Task<object>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = 0; // 0 queued, 1 started, 2 canceled/rejected
        using var registration = token.Register(() =>
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) completion.TrySetCanceled(token);
        });
        async void Run()
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
            try { completion.TrySetResult(await operation()); }
            catch (OperationCanceledException) { completion.TrySetCanceled(token); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }
        if (hasThreadAccess) Run();
        else if (!enqueue(Run) && Interlocked.CompareExchange(ref state, 2, 0) == 0)
            completion.TrySetException(new AutomationException("gui_unavailable", "GUI dispatcher is unavailable."));
        return await completion.Task.ConfigureAwait(false);
    }
}

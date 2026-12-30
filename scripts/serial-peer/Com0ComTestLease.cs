using System.Diagnostics;

namespace SerialMonitor.Tools;

// All cooperating test processes reserve both virtual pairs as one unit.
// Use object existence, not thread ownership. The last handle closes even
// after a crash and an async continuation can safely dispose the lease.
internal sealed class Com0ComTestLease : IDisposable
{
    internal const string SuiteName = @"Global\SerialMonitor.Com0Com.Tests.v1";
    private const string ReceiverTicket = "SERIAL_MONITOR_BENCHMARK_RECEIVER";
    private readonly EventWaitHandle _lease;
    private readonly string _name;
    private EventWaitHandle? _invitation;
    private readonly string _ticket = Guid.NewGuid().ToString("N");

    private Com0ComTestLease(string name, EventWaitHandle lease) => (_name, _lease) = (name, lease);

    internal static Task<Com0ComTestLease> AcquireAsync(CancellationToken token, Action<string>? report = null) =>
        AcquireAsync(SuiteName, TimeSpan.FromSeconds(20), token, report);

    internal static async Task<Com0ComTestLease> AcquireAsync(string name, TimeSpan timeout,
        CancellationToken token, Action<string>? report = null)
    {
        var timer = Stopwatch.StartNew();
        var waiting = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (waiting && timer.Elapsed >= timeout)
                throw new TimeoutException($"Another com0com test still owns the virtual pairs after {timer.ElapsedMilliseconds} ms. No test port was opened.");
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out var created);
            if (created)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    report?.Invoke($"com0com lease acquired after {timer.ElapsedMilliseconds} ms.");
                    return new(name, handle);
                }
                catch { handle.Dispose(); throw; }
            }
            // Never retain a contender's handle while waiting for removal.
            handle.Dispose();
            if (!waiting) report?.Invoke("Another com0com test owns the virtual pairs. Waiting for release.");
            waiting = true;
            var left = timeout - timer.Elapsed;
            if (left > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(left.TotalMilliseconds, 1, 100)), token)
                    .ConfigureAwait(false);
        }
    }

    // The benchmark receiver joins only its own parent's lease. It holds a
    // second handle while reading, so an interrupted parent cannot release
    // the ports to another suite before the receiver exits.
    internal void InviteReceiver(ProcessStartInfo start)
    {
        ObjectDisposedException.ThrowIf(_lease.SafeWaitHandle.IsClosed, this);
        _invitation ??= new EventWaitHandle(false, EventResetMode.ManualReset, _name + "." + _ticket);
        start.Environment[ReceiverTicket] = _ticket;
    }

    internal static EventWaitHandle JoinReceiver() =>
        JoinReceiver(SuiteName, Environment.GetEnvironmentVariable(ReceiverTicket));

    internal static EventWaitHandle JoinReceiver(string name, string? ticket)
    {
        if (!Guid.TryParseExact(ticket, "N", out _))
            throw new InvalidOperationException("The receiver must be started by the com0com benchmark.");
        var lease = EventWaitHandle.OpenExisting(name);
        try
        {
            using var invitation = EventWaitHandle.OpenExisting(name + "." + ticket);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    public void Dispose()
    {
        _invitation?.Dispose();
        _lease.Dispose();
    }
}

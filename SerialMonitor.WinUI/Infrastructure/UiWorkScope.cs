using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace SerialMonitor.WinUI.Infrastructure;

// Match the UI thread and the monotonic timestamp of one outstanding probe.
internal readonly record struct UiStackRequest(int ThreadId, long Posted, bool Waiting)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{ThreadId} {Posted} {(Waiting ? "waiting" : "done")}");
}

// For synchronous UI callbacks only. Normal calls read a clock twice. No
// stack walking per log line, device text, local variables or source paths.
internal readonly struct UiWorkScope : IDisposable
{
    private readonly string _operation;
    private readonly TimeProvider _clock;
    private readonly Action<string> _report;
    private readonly long _start;

    internal UiWorkScope(string operation, TimeProvider clock, Action<string> report)
    {
        _operation = operation;
        _clock = clock;
        _report = report;
        _start = clock.GetTimestamp();
    }

    public static UiWorkScope Start([CallerMemberName] string operation = "") =>
        new(operation, TimeProvider.System, RuntimeDiagnostics.RecordUiWork);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        try
        {
            var elapsed = _clock.GetElapsedTime(_start);
            if (elapsed.TotalMilliseconds < 100) return;
            var message = new StringBuilder();
            message.AppendLine($"{DateTimeOffset.UtcNow:O} UI returned from {_operation} after {(long)elapsed.TotalMilliseconds}ms");
            var trace = new StackTrace(1, false);
            for (int i = 0; i < Math.Min(trace.FrameCount, 24); i++)
            {
                var method = trace.GetFrame(i)?.GetMethod();
                if (method is not null)
                    message.Append(method.DeclaringType?.Name).Append('.').AppendLine(method.Name);
            }
            _report(message.ToString());
        }
        catch (Exception) { /* Diagnostics must not change the callback result. */ }
    }
}

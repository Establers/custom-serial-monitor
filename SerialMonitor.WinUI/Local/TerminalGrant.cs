using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI;

// A new object and pipe ID for every opt-in. No grant is persisted or transferred to a new process.
internal sealed class TerminalGrant(LocalTerminalSession session, AutomationScopeState window, bool allowInput,
    string name, string program, Func<CancellationToken, Task<string>> snapshot)
{
    private sealed record Observation(string Revision, long Version, string Screen, bool Stable);
    private readonly SemaphoreSlim _observe = new(1, 1);
    private readonly CancellationTokenSource _revoked = new();
    private readonly HashSet<string> _requests = new(StringComparer.Ordinal);
    private volatile Observation? _last;
    private volatile string _name = name;
    private bool _consumed;

    internal string Id { get; } = $"instance-{Guid.NewGuid():N}";
    internal bool AllowsInput => allowInput;
    internal void Rename(string caption)
    {
        _name = caption;
        session.ViewChanged();
    }
    internal bool Available => !_revoked.IsCancellationRequested && session.AcceptingInput &&
        window.Scope >= (allowInput ? AutomationScope.Full : AutomationScope.ReadOnly);
    internal void Revoke()
    {
        _ = _revoked.CancelAsync();
        session.ViewChanged();
    }

    private void Check()
    {
        if (!Available) throw new AutomationException("permission_denied", "Terminal sharing is no longer active.");
    }

    internal async Task<AutomationResponse> HandleAsync(AutomationRequest request, CancellationToken cancel)
    {
        var input = request.Operation == "terminal_input";
        try
        {
            Check();
            var args = request.Arguments;
            TerminalProtocol.Validate(request.Operation, args);
            if (request.Operation == "terminal_list")
                return AutomationResponse.Ok(new { terminalId = Id, tabName = _name, program, allowInput });
            if (args.String("terminalId") != Id)
                throw new AutomationException("terminal_not_found", "This terminal grant has changed. List terminals again.");
            if (input && !allowInput)
                throw new AutomationException("permission_denied", "This terminal permits screen reading only.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_revoked.Token, cancel);
            var wait = args.Integer("waitMs", 0);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(wait + 4000));
            var token = deadline.Token;
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                var previous = args.String("after");
                var activity = session.Activity;
                if (!input && ((!activity.Idle && Stopwatch.GetElapsedTime(start).TotalMilliseconds < Math.Max(225, wait)) ||
                    (previous is not null && wait > 0 && _last is { Stable: true } last &&
                    previous == last.Revision && activity.Version == last.Version &&
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds < wait)))
                {
                    await Task.Delay(75, token).ConfigureAwait(false);
                    continue;
                }

                if (!await _observe.WaitAsync(input ? 0 : 1000, token).ConfigureAwait(false))
                    throw new AutomationException("busy", "Terminal observation is in progress. Read the screen again.");
                try
                {
                    Check();
                    if (input)
                    {
                        if (_requests.Contains(args.String("requestId")!))
                            throw new AutomationException("duplicate_request", "Input was already attempted. Do not replay it.");
                        if (_consumed || _last is null || _last.Revision != args.String("revision")) throw Stale();
                    }
                    var before = session.Activity;
                    var raw = await snapshot(token).WaitAsync(token).ConfigureAwait(false);
                    var after = session.Activity;
                    token.ThrowIfCancellationRequested();
                    Check();
                    using var parsed = JsonDocument.Parse(raw);
                    var screen = parsed.RootElement;
                    if (screen.ValueKind != JsonValueKind.Object || !screen.TryGetProperty("scrolled", out var scrolled))
                        throw new AutomationException("terminal_unavailable", "The terminal screen is not ready.");
                    var stable = before.Idle && after.Idle && before.Version == after.Version;
                    var editable = stable && !scrolled.GetBoolean() && !screen.GetProperty("truncated").GetBoolean()
                        && !screen.GetProperty("composing").GetBoolean();
                    var sameScreen = _last?.Screen == raw;
                    var same = sameScreen && _last!.Version == after.Version && _last.Stable == stable;
                    if (input)
                    {
                        if (!same || !editable) throw Stale();
                        if (_requests.Count >= 4096)
                            throw new AutomationException("request_limit", "Turn sharing off and grant access again.");
                        var text = TerminalProtocol.Encode(args, screen.GetProperty("applicationCursor").GetBoolean());
                        var requestId = args.String("requestId")!;
                        _requests.Add(requestId);
                        _consumed = true;
                        if (!await session.SendAgentAsync(text, after.Version, () => Available, token).ConfigureAwait(false))
                            throw Stale();
                        return AutomationResponse.Ok(new { terminalId = Id, requestId, written = true,
                            guidance = "Only input delivery is confirmed. Read the resulting screen." });
                    }
                    var changed = previous is null || previous != _last?.Revision || !sameScreen;
                    if ((stable && changed) || Stopwatch.GetElapsedTime(start).TotalMilliseconds >= wait)
                    {
                        if (!same || !stable)
                        {
                            _last = new(Guid.NewGuid().ToString("N"), after.Version, raw, stable);
                            _consumed = !stable;
                        }
                        Check();
                        return AutomationResponse.Ok(new { terminalId = Id, revision = _last!.Revision, changed,
                            canInput = allowInput && editable && !_consumed, screen });
                    }
                }
                finally { _observe.Release(); }
                await Task.Delay(75, token).ConfigureAwait(false);
            }
        }
        catch (AutomationException ex) { return AutomationResponse.Fail(ex.Code, ex.Message); }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return AutomationResponse.Fail("invalid_argument", "Invalid terminal request or screen.");
        }
        catch (Exception)
        {
            return input
                ? AutomationResponse.Fail("input_uncertain", "Delivery unknown. Do not repeat input. Check the current screen.")
                : AutomationResponse.Fail("terminal_unavailable", "The terminal was closed, revoked or did not respond.");
        }
    }

    private static AutomationException Stale() => new("terminal_changed",
        "The screen, scroll position, user input or session changed. Read again before deciding on new input.");
}

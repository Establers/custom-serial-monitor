using System.Diagnostics;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI;

internal enum TerminalPermission { Ask, ReadOnly, ReadWrite }

internal sealed record TerminalApproval(string? Text, string? Key, bool Enter)
{
    public bool IsInput => Text is not null || Key is not null;
}

// Preferences can persist. Each endpoint and process always gets a fresh grant and ID.
internal sealed class TerminalGrant(LocalTerminalSession session, AutomationScopeState window, TerminalPermission permission,
    string name, string program, Func<CancellationToken, Task<string>> snapshot,
    Func<TerminalApproval, CancellationToken, Task<bool>>? approve = null, Func<bool>? connected = null,
    TimeSpan? approvalLimit = null, Func<bool>? permissionCurrent = null)
{
    private sealed record Observation(string Revision, long Version, string Screen, bool Stable);
    private readonly SemaphoreSlim _observe = new(1, 1);
    private readonly CancellationTokenSource _revoked = new();
    private readonly HashSet<string> _requests = new(StringComparer.Ordinal);
    private volatile Observation? _last;
    private volatile string _name = name;
    private bool _consumed;
    private int _asking;
    internal static readonly TimeSpan ApprovalLimit = TimeSpan.FromSeconds(30);

    internal string Id { get; } = $"instance-{Guid.NewGuid():N}";
    internal bool AllowsInput => permission != TerminalPermission.ReadOnly && window.Scope == AutomationScope.Full;
    internal void Rename(string caption)
    {
        _name = caption;
        session.ViewChanged();
    }
    internal bool Available => !_revoked.IsCancellationRequested && session.AcceptingInput &&
        (connected?.Invoke() ?? true) && Enum.IsDefined(permission) &&
        window.Scope >= (permission == TerminalPermission.ReadWrite ? AutomationScope.Full : AutomationScope.ReadOnly);
    internal void Revoke()
    {
        _ = _revoked.CancelAsync();
        session.ViewChanged();
    }

    private void Check()
    {
        if (!Available || permissionCurrent?.Invoke() == false)
            throw new AutomationException("permission_denied", "Terminal sharing is no longer active.");
    }

    internal async Task<AutomationResponse> HandleAsync(AutomationRequest request, CancellationToken cancel)
    {
        var input = request.Operation == "terminal_input";
        var asking = false;
        try
        {
            Check();
            var args = request.Arguments;
            TerminalProtocol.Validate(request.Operation, args);
            if (request.Operation == "terminal_list")
                return AutomationResponse.Ok(new { terminalId = Id, tabName = _name, program, allowInput = AllowsInput,
                    requiresApproval = permission == TerminalPermission.Ask });
            if (args.String("terminalId") != Id)
                throw new AutomationException("terminal_not_found", "This terminal grant has changed. List terminals again.");
            if (input && !AllowsInput)
                throw new AutomationException("permission_denied", "This terminal permits screen reading only.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_revoked.Token, cancel);
            var wait = args.Integer("waitMs", 0);
            var previous = args.String("after");
            long? approvedFrame = null;
            if (permission == TerminalPermission.Ask)
            {
                if (approve is null) throw new AutomationException("permission_denied", "No approval UI is available.");
                if (Interlocked.CompareExchange(ref _asking, 1, 0) != 0)
                    throw new AutomationException("busy", "A request is awaiting approval.");
                asking = true;
                if (input)
                {
                    CheckRequest(args);
                    var current = session.Activity;
                    if (!current.Idle || !_last!.Stable || current.Version != _last.Version) throw Stale();
                    // A refused request ID cannot be replayed to present the same approval again.
                    _requests.Add(args.String("requestId")!);
                }
                else
                {
                    // Wait for the requested frame before asking, without reading its contents.
                    // Consent to this screen must not transfer to future output.
                    var waiting = Stopwatch.GetTimestamp();
                    while (true)
                    {
                        var activity = session.Activity;
                        var elapsed = Stopwatch.GetElapsedTime(waiting).TotalMilliseconds;
                        if (activity.Idle && (elapsed >= wait || previous != _last?.Revision ||
                            _last?.Version != activity.Version)) break;
                        if (elapsed >= Math.Max(225, wait)) throw Stale();
                        await Task.Delay(75, deadline.Token).ConfigureAwait(false);
                    }
                    approvedFrame = session.Activity.Version;
                    wait = 0;
                }
                using var decision = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                decision.CancelAfter(approvalLimit ?? ApprovalLimit);
                try
                {
                    var preview = new TerminalApproval(args.String("text"), args.String("key"),
                        args.TryGetProperty("enter", out var enter) && enter.GetBoolean());
                    if (!await approve(preview, decision.Token).WaitAsync(decision.Token).ConfigureAwait(false))
                        throw new AutomationException("permission_denied", "The request was declined. No data was shared or typed.");
                    decision.Token.ThrowIfCancellationRequested();
                    Check();
                }
                catch (OperationCanceledException)
                {
                    throw new AutomationException(deadline.IsCancellationRequested ? "permission_denied" : "approval_timeout",
                        "Approval was canceled or expired. No data was shared or typed.");
                }
            }
            deadline.CancelAfter(TimeSpan.FromMilliseconds(wait + 4000));
            var token = deadline.Token;
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                var activity = session.Activity;
                if (approvedFrame is { } approved && (!activity.Idle || activity.Version != approved)) throw Stale();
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
                    if (input && !asking) CheckRequest(args);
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
                    if (approvedFrame is { } frame && (!stable || after.Version != frame || scrolled.GetBoolean()))
                        throw Stale();
                    var editable = stable && !scrolled.GetBoolean() && !screen.GetProperty("truncated").GetBoolean()
                        && !screen.GetProperty("composing").GetBoolean();
                    var sameScreen = _last?.Screen == raw;
                    var same = sameScreen && _last!.Version == after.Version && _last.Stable == stable;
                    if (input)
                    {
                        if (!same || !editable || !AllowsInput) throw Stale();
                        var text = TerminalProtocol.Encode(args, screen.GetProperty("applicationCursor").GetBoolean());
                        var requestId = args.String("requestId")!;
                        if (!asking) _requests.Add(requestId);
                        _consumed = true;
                        if (!await session.SendAgentAsync(text, after.Version, () => Available && AllowsInput, token, permissionCurrent).ConfigureAwait(false))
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
                            canInput = AllowsInput && editable && !_consumed, inputPaused = session.InputPaused,
                            requiresApproval = asking, screen });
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
        finally { if (asking) Volatile.Write(ref _asking, 0); }
    }

    private void CheckRequest(JsonElement args)
    {
        if (_requests.Contains(args.String("requestId")!))
            throw new AutomationException("duplicate_request", "Input was already attempted. Do not replay it.");
        if (_consumed || _last is null || _last.Revision != args.String("revision")) throw Stale();
        if (_requests.Count >= 4096)
            throw new AutomationException("request_limit", "Turn sharing off and grant access again.");
    }

    private static AutomationException Stale() => new("terminal_changed",
        "The screen, scroll position, user input or session changed. Read again before deciding on new input.");
}

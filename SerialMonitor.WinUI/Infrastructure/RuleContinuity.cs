using SerialMonitor.WinUI.Models;
using static SerialMonitor.WinUI.Infrastructure.LogRuleMatcher;

namespace SerialMonitor.WinUI.Infrastructure;

internal sealed record RulePlan(CompiledEventRule[] Rules, LogRuleMatchMode Mode, object Scope);

// Share one immutable receipt across a configuration's queued records.
// Neither the parser nor the event worker needs to consult UI collections.
internal sealed record RuleReceipt(RulePlan Events, CompiledHighlightRule[] Highlights)
{
    // Only a completed, unchanged input may reuse a regex verdict. A shared
    // engine has identical pattern and options, but each wrapper retains its
    // own timeout state. Unindexed rules continue through the normal path.
    private readonly Dictionary<System.Text.RegularExpressions.Regex, int>? _slots = Index(Events, Highlights);

    private static Dictionary<System.Text.RegularExpressions.Regex, int>? Index(
        RulePlan events, CompiledHighlightRule[] highlights)
    {
        if (events.Mode != LogRuleMatchMode.Terminal) return null;
        Dictionary<System.Text.RegularExpressions.Regex, int>? slots = null;
        foreach (var rule in highlights)
        {
            if (!rule.Rule.Enabled || rule.Regex is not { } regex) continue;
            slots ??= new();
            if (slots.Count == 32) break;
            slots.TryAdd(regex.Engine, 2 * slots.Count);
        }
        return slots;
    }

    internal int Slot(RuleRegex rule) => _slots?.GetValueOrDefault(rule.Engine, -1) ?? -1;

    internal bool Continues(RuleReceipt? next) => ReferenceEquals(this, next) ||
        (next is not null && ReferenceEquals(Events.Scope, next.Events.Scope) &&
            (ReferenceEquals(Highlights, next.Highlights) || RuleContinuity.ColorsOnly(Highlights, next.Highlights)));
}

internal sealed class RuleReceiptSource(Func<RulePlan> events, Func<CompiledHighlightRule[]> highlights)
{
    private RuleReceipt? _cached;

    internal RuleReceipt Capture()
    {
        var current = Volatile.Read(ref _cached);
        var plan = events();
        var colors = highlights();
        if (current is not null && ReferenceEquals(current.Events, plan) && ReferenceEquals(current.Highlights, colors))
            return current;
        var updated = new RuleReceipt(plan, colors);
        Volatile.Write(ref _cached, updated);
        return updated;
    }
}

// A UI row and an event may be consumed at different times. Both use the
// producer's stream identity and sequence, independent of TX and UI wrapping.
internal readonly record struct RulePosition(long Stream, long? Sequence, LogRuleMatchMode Mode)
{
    internal RulePosition(LogLine line) : this(line.RxStreamId, line.SequenceNumber, line.ContentMode) { }

    internal bool HasGap(LogLine next) => Stream == next.RxStreamId && Sequence is long previous &&
        next.SequenceNumber is long current && current != previous + 1;

    internal bool Changed(LogLine next) => Stream != next.RxStreamId || Mode != next.ContentMode;
}

internal static class RuleContinuity
{
    internal static bool ColorsOnly(CompiledHighlightRule[]? before, CompiledHighlightRule[] after)
    {
        if (before is null || !SameFilterConditions(before, after)) return false;
        bool changed = false;
        for (int i = 0; i < before.Length; i++)
        {
            var a = before[i].Rule;
            var b = after[i].Rule;
            if (a.Priority != b.Priority || a.Name != b.Name) return false;
            changed |= a.ForegroundColor != b.ForegroundColor || a.BackgroundColor != b.BackgroundColor;
        }
        return changed;
    }

    internal static bool SameEvents(CompiledEventRule[] before, CompiledEventRule[] after)
    {
        if (before.Length != after.Length) return false;
        for (int i = 0; i < before.Length; i++)
        {
            var a = before[i].Rule;
            var b = after[i].Rule;
            if (a.Name != b.Name || a.Keyword != b.Keyword || a.Enabled != b.Enabled || a.Mode != b.Mode ||
                a.UseRegex != b.UseRegex || a.CaseSensitive != b.CaseSensitive || a.MatchDirection != b.MatchDirection ||
                a.TriggerSequenceName != b.TriggerSequenceName || a.ShowInEventList != b.ShowInEventList ||
                a.TrayNotificationEnabled != b.TrayNotificationEnabled || a.SoundNotificationEnabled != b.SoundNotificationEnabled ||
                a.PopupNotificationEnabled != b.PopupNotificationEnabled || a.NotificationCooldownSeconds != b.NotificationCooldownSeconds)
                return false;
        }
        return true;
    }

    internal static void Rebind<TKey, TValue>(Dictionary<TKey, TValue> tails, TKey[] before, TKey[] after)
        where TKey : class
    {
        if (tails.Count == 0) return;
        for (int i = 0; i < before.Length; i++)
            if (tails.Remove(before[i], out var value)) tails[after[i]] = value;
    }
}

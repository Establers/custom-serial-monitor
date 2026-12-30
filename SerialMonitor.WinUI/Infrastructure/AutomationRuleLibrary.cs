using System.Security.Cryptography;
using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// Work only on detached rules. No live collections or detector state are
// changed until every edit has been validated and the profile is durable.
internal static class AutomationRuleLibrary
{
    internal const int MaxRules = 1000;

    internal sealed record Result(string Op, Guid Id, string Name, string Mode, bool Enabled, string Scope);
    internal sealed record Plan(List<LogRule> Rules, List<Result> Results, string Revision)
    {
        internal bool Shared => Results.Any(r => r.Scope == "shared");
        internal bool Changed => Results.Any(r => r.Scope != "unchanged");

        internal object Reply(bool dryRun) => new
        {
            dryRun, persisted = Changed && !dryRun, revision = Revision,
            added = Count("add"), updated = Count("update"), deleted = Count("delete"),
            unchanged = Results.Count(r => r.Scope == "unchanged"), results = Results
        };

        private int Count(string op) => Results.Count(r => r.Op == op && r.Scope != "unchanged");
    }

    internal static object Page(IReadOnlyList<LogRule> source, JsonElement args, CancellationToken token)
    {
        var revision = CheckRevision(source, args, token);
        var mode = args.String("mode");
        var sample = SampleLine(args);
        Guid? id = args.String("id") is { } key ? Guid.Parse(key) : null;
        var name = args.String("name")?.Trim();
        var offset = args.Integer("offset", 0);
        var limit = args.Integer("limit", 100);
        var rules = new List<object>();
        var total = 0;
        var bytes = 0;
        foreach (var rule in source)
        {
            token.ThrowIfCancellationRequested();
            if (mode is not null && Mode(rule) != mode ||
                id is not null && rule.TabRuleId != id ||
                name is not null && !MatchesName(rule, name) ||
                args.TryGetProperty("enabled", out var enabled) && rule.Enabled != enabled.GetBoolean() ||
                sample is not null && !MatchesSample(rule, sample)) continue;
            if (total++ < offset || rules.Count == limit) continue;
            if (rule.Name.Length > 512 || rule.Keyword.Length > AutomationRuleInput.MaxKeyword ||
                rule.TriggerSequenceName?.Length > 512)
                throw new AutomationException("definition_too_large", $"Rule {rule.TabRuleId} exceeds automation limits. Shorten it in the GUI.");
            var item = new
            {
                id = rule.TabRuleId, rule.Name, mode = Mode(rule), rule.Keyword, rule.Enabled, regex = rule.UseRegex,
                direction = rule.MatchDirection switch { HighlightMatchDirection.Both => "both", HighlightMatchDirection.TxOnly => "tx", _ => "rx" },
                rxSource = rule.MatchDirection switch
                {
                    HighlightMatchDirection.DeviceRx => "device",
                    HighlightMatchDirection.ExternalTx => "external",
                    _ => null
                },
                rule.CaseSensitive, @event = rule.UseForEvent, highlight = rule.UseForHighlight, filter = rule.UseAsViewFilter,
                foreground = rule.ForegroundColor, background = rule.BackgroundColor ?? "none", rule.Priority,
                tray = rule.TrayNotificationEnabled, sound = rule.SoundNotificationEnabled, popup = rule.PopupNotificationEnabled,
                cooldownSeconds = rule.NotificationCooldownSeconds, triggerSequence = rule.TriggerSequenceName
            };
            bytes += JsonSerializer.SerializeToUtf8Bytes(item, AutomationJson.Options).Length;
            if (bytes > 128 * 1024 && rules.Count > 0) limit = rules.Count;
            else rules.Add(item);
        }
        if (offset > total) throw new AutomationException("invalid_argument", "offset exceeds the number of matching rules.");
        var nextOffset = offset + rules.Count;
        return new { rules, revision, totalCount = total, offset, nextOffset, hasMore = nextOffset < total };
    }

    private static LogLine? SampleLine(JsonElement args)
    {
        if (args.String("sample") is not { } input) return null;
        var direction = args.String("direction") == "tx" ? LogDirection.Tx : LogDirection.Rx;
        if (args.String("mode") == "terminal") return new(default, direction, input);
        if (!LogRuleMatcher.TryParseHexPattern(input, out var bytes, out var error))
            throw Invalid("Invalid HEX sample: " + error);
        return new(default, direction, "", bytes, contentMode: LogRuleMatchMode.Hex);
    }

    // Match a detached line directly. It must never enter the serial or event pipeline.
    private static bool MatchesSample(LogRule rule, LogLine line)
    {
        if (!rule.Enabled) return false;
        var pattern = new HighlightRule
        {
            Name = rule.Name, Keyword = rule.Keyword, Mode = rule.Mode, MatchDirection = rule.MatchDirection,
            CaseSensitive = rule.CaseSensitive, UseRegex = rule.UseRegex
        };
        var matches = LogRuleMatcher.IsMatch(line, pattern, rule.Mode, out var error);
        if (error is not null) throw Invalid($"Rule {rule.TabRuleId}: {error}");
        return matches;
    }

    internal static Plan Prepare(IReadOnlyList<LogRule> source, IReadOnlyList<string> triggerNames, JsonElement args, CancellationToken token)
    {
        var revision = CheckRevision(source, args, token);
        var rules = source.ToList();
        var targets = new HashSet<Guid>();
        var results = new List<Result>();
        foreach (var change in args.GetProperty("changes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var op = change.String("op")!;
                // Resolve against the original list. A rename/delete must never
                // redirect a later name-based edit to another rule.
                var original = op == "add" ? null : Find(source, change);
                if (original is not null && !targets.Add(original.TabRuleId))
                    throw Invalid("Change each existing rule only once per batch.");
                var rule = original?.Clone() ?? new LogRule();
                var scope = "shared";
                if (op == "delete") rules.Remove(original!);
                else
                {
                    Patch(rule, change, triggerNames);
                    if (original is null)
                    {
                        var duplicate = rules.FirstOrDefault(r => SameSettings(rule, r));
                        if (duplicate is null) rules.Add(rule);
                        else { rule = duplicate; scope = "unchanged"; }
                    }
                    else
                    {
                        if (SameSettings(rule, original)) scope = "unchanged";
                        else if (rule.HasSameDefinition(original)) scope = "tab";
                        rules[rules.IndexOf(original)] = rule;
                    }
                }
                results.Add(new(op, rule.TabRuleId, rule.Name, Mode(rule), rule.Enabled, scope));
            }
            catch (AutomationException ex) { throw new AutomationException(ex.Code, $"Change {results.Count + 1}: {ex.Message}"); }
        }
        if (rules.Count > Math.Max(MaxRules, source.Count))
            throw new AutomationException("rule_limit", $"Automation can register at most {MaxRules} rules.");
        var preview = args.TryGetProperty("dryRun", out var flag) && flag.GetBoolean();
        return new(rules, results, preview ? revision : Revision(rules, token));
    }

    private static LogRule Find(IReadOnlyList<LogRule> source, JsonElement change)
    {
        Guid? id = change.String("id") is { } key ? Guid.Parse(key) : null;
        var name = change.String("name")?.Trim();
        var matches = source.Where(rule => id.HasValue ? rule.TabRuleId == id : MatchesName(rule, name!));
        var found = matches.Take(2).ToArray();
        return found.Length switch
        {
            1 => found[0],
            0 => throw new AutomationException("rule_not_found", "Rule not found. Check rule list."),
            _ => throw new AutomationException("rule_ambiguous", "Multiple matching rules. Choose an id from rule list.")
        };
    }

    private static bool MatchesName(LogRule rule, string name) => string.Equals(rule.Name, name, StringComparison.OrdinalIgnoreCase);
    private static string Mode(LogRule rule) => rule.Mode == LogRuleMatchMode.Hex ? "hex" : "terminal";
    internal static bool SameSettings(LogRule a, LogRule b) => a.HasSameDefinition(b) &&
        a.Enabled == b.Enabled && TabRuleOptions.From(a) == TabRuleOptions.From(b);

    private static void Patch(LogRule rule, JsonElement change, IReadOnlyList<string> triggerNames)
    {
        var add = change.String("op") == "add";
        if (change.String("mode") is { } mode) rule.Mode = mode == "hex" ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;
        if (change.String("keyword") is { } keyword) rule.Keyword = keyword;
        if (rule.Mode == LogRuleMatchMode.Hex) rule.Keyword = rule.Keyword.Trim();
        rule.Name = change.String(add ? "name" : "rename")?.Trim() ?? (add ? rule.Keyword.Trim() : rule.Name);
        if (rule.Name.Length > 512) throw Invalid("Use a rule name of up to 512 characters.");
        if (change.String("direction") is { } direction)
            rule.MatchDirection = direction switch { "rx" => HighlightMatchDirection.RxOnly, "tx" => HighlightMatchDirection.TxOnly, _ => HighlightMatchDirection.Both };
        if (change.String("foreground") is { } foreground) rule.ForegroundColor = Color(foreground);
        if (change.String("background") is { } background)
            rule.BackgroundColor = background.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                background.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : Color(background);
        if (change.String("triggerSequence") is { } sequence)
        {
            rule.TriggerSequenceName = sequence.Length == 0 ? null :
                triggerNames.FirstOrDefault(s => string.Equals(s, sequence.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid("Select an existing sequence with enabled steps, or use an empty string to clear the link.");
            if (add && rule.TriggerSequenceName is not null) rule.Enabled = false;
        }
        if (rule.TriggerSequenceName is not null && !CommandSequenceTriggerPolicy.SupportsRxTrigger(rule.MatchDirection))
            throw Invalid("A TX-only rule cannot trigger a sequence. Clear triggerSequence first.");
        rule.Enabled = Flag("enabled", rule.Enabled);
        rule.UseRegex = Flag("regex", rule.UseRegex);
        rule.CaseSensitive = Flag("caseSensitive", rule.CaseSensitive);
        rule.UseForEvent = Flag("event", rule.UseForEvent);
        rule.UseForHighlight = Flag("highlight", rule.UseForHighlight);
        rule.UseAsViewFilter = Flag("filter", rule.UseAsViewFilter);
        rule.TrayNotificationEnabled = Flag("tray", rule.TrayNotificationEnabled);
        rule.SoundNotificationEnabled = Flag("sound", rule.SoundNotificationEnabled);
        rule.PopupNotificationEnabled = Flag("popup", rule.PopupNotificationEnabled);
        rule.NotificationCooldownSeconds = change.Integer("cooldownSeconds", rule.NotificationCooldownSeconds);
        rule.Priority = change.Integer("priority", rule.Priority);
        if (!LogRuleValidation.TryValidatePattern(rule, out var error)) throw Invalid(error);

        bool Flag(string key, bool fallback) => change.TryGetProperty(key, out var flag) ? flag.GetBoolean() : fallback;
        static string Color(string value) => AutomationRuleInput.Colors.First(c => c.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    private static string CheckRevision(IReadOnlyList<LogRule> rules, JsonElement args, CancellationToken token)
    {
        var revision = Revision(rules, token);
        if (args.String("revision") is { } expected && !revision.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new AutomationException("rule_conflict", "Rules changed. Review rule list again.");
        return revision;
    }

    private static string Revision(IEnumerable<LogRule> rules, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rule in rules)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(rule, AutomationJson.Options));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static AutomationException Invalid(string message) => new("invalid_argument", message);
}

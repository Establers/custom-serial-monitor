using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class AutomationRuleLibraryTests
{
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, AutomationJson.Options);

    private static AutomationRuleLibrary.Plan Prepare(LogRule[] rules, string changes, bool dryRun = false, string? revision = null)
    {
        var args = Args(new { changes = JsonSerializer.Deserialize<JsonElement>(changes), dryRun, revision });
        AutomationArguments.Validate("rule_apply", args);
        return AutomationRuleLibrary.Prepare(rules, new[] { "Boot" }, args, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void BundledBatchParsesThroughCliAndAddsFourRulesWithoutTriggers()
    {
        var request = CliRuleInput.Parse(["apply", "--file", Path.Combine(AppContext.BaseDirectory, "docs", "rule_batch_example.json")]);
        AutomationArguments.Validate(request.Operation, request.Arguments);
        var plan = AutomationRuleLibrary.Prepare(Array.Empty<LogRule>(), Array.Empty<string>(),
            request.Arguments, TestContext.Current.CancellationToken);
        Assert.Equal(2, plan.Rules.Count(rule => rule.Mode == LogRuleMatchMode.Hex));
        Assert.Equal(2, plan.Rules.Count(rule => rule.Mode == LogRuleMatchMode.Terminal));
        Assert.All(plan.Rules, rule => Assert.Null(rule.TriggerSequenceName));
    }

    [Fact]
    public void MaximumBatchCanBeAddedDisabledAndDeletedByStableId()
    {
        var additions = Enumerable.Range(0, 200).Select(i => new { op = "add", mode = "terminal", keyword = $"Line {i}" });
        var first = Prepare([], JsonSerializer.Serialize(additions));
        Assert.Equal(200, first.Rules.Count);
        var edits = first.Rules.Select(rule => new { op = "update", id = rule.TabRuleId, enabled = false });
        var disabled = Prepare(first.Rules.ToArray(), JsonSerializer.Serialize(edits), revision: first.Revision);
        Assert.All(disabled.Rules, rule => Assert.False(rule.Enabled));
        Assert.False(disabled.Shared);
        var deletes = disabled.Rules.Select(rule => new { op = "delete", id = rule.TabRuleId });
        var empty = Prepare(disabled.Rules.ToArray(), JsonSerializer.Serialize(deletes), revision: disabled.Revision);
        Assert.Empty(empty.Rules);
        Assert.Equal(200, Args(empty.Reply(false)).Integer("deleted", 0));
    }

    [Fact]
    public void BatchPreservesWhitespaceAndOverridesOnlySpecifiedFields()
    {
        var source = new LogRule { Name = "before", Keyword = "  key ", UseAsViewFilter = true,
            MatchDirection = HighlightMatchDirection.TxOnly, BackgroundColor = "Green", Priority = 90 };
        var plan = Prepare([source, new() { Name = "old", Keyword = "old" }], """
            [{"op":"add","name":"Frame","mode":"hex","keyword":" 01 FF ","direction":"rx","event":true,"highlight":false},
             {"op":"update","name":"BEFORE","rename":"after","background":"none","foreground":"blue","sound":true,"cooldownSeconds":5},
             {"op":"delete","name":"old"}]
            """);
        Assert.True(plan.Shared);
        Assert.Equal(2, plan.Rules.Count);
        var edited = plan.Rules[0];
        Assert.Equal("after", edited.Name);
        Assert.Equal(source.TabRuleId, edited.TabRuleId);
        Assert.Equal("  key ", edited.Keyword);
        Assert.True(edited.UseAsViewFilter);
        Assert.True(edited.SoundNotificationEnabled);
        Assert.Equal(5, edited.NotificationCooldownSeconds);
        Assert.Equal(HighlightMatchDirection.TxOnly, edited.MatchDirection);
        Assert.Equal(90, edited.Priority);
        Assert.Null(edited.BackgroundColor);
        Assert.Equal("Blue", edited.ForegroundColor);
        var frame = plan.Rules[1];
        Assert.Equal(LogRuleMatchMode.Hex, frame.Mode);
        Assert.Equal("01 FF", frame.Keyword);
        Assert.True(frame.UseForEvent);
        Assert.False(frame.UseForHighlight);
        Assert.Equal(HighlightMatchDirection.RxOnly, frame.MatchDirection);
        Assert.Equal("before", source.Name);
        var reply = Args(plan.Reply(false));
        Assert.Equal(1, reply.Integer("added", 0));
        Assert.Equal(1, reply.Integer("updated", 0));
        Assert.Equal(1, reply.Integer("deleted", 0));
        Assert.True(reply.GetProperty("persisted").GetBoolean());
    }

    [Theory]
    [InlineData("""{"op":"add","mode":"hex","keyword":"AA ??"}""", "invalid_argument")]
    [InlineData("""{"op":"add","mode":"hex","keyword":"AA","regex":true}""", "invalid_argument")]
    [InlineData("""{"op":"add","mode":"terminal","keyword":"(?=test)","regex":true}""", "invalid_argument")]
    [InlineData("""{"op":"delete","name":"gone"}""", "rule_not_found")]
    [InlineData("""{"op":"delete","name":"x"}""", "invalid_argument")]
    [InlineData("""{"op":"add","mode":"terminal","keyword":"test","triggerSequence":"missing"}""", "invalid_argument")]
    [InlineData("""{"op":"add","mode":"terminal","keyword":"test","direction":"tx","triggerSequence":"Boot"}""", "invalid_argument")]
    public void InvalidSecondChangeLeavesTheOriginalIntact(string invalid, string code)
    {
        var original = new LogRule { Name = "x", Keyword = "x" };
        var error = Assert.Throws<AutomationException>(() => Prepare([original],
            """[{"op":"update","name":"x","enabled":false},""" + invalid + "]"));
        Assert.Equal(code, error.Code);
        Assert.Contains("Change 2", error.Message);
        Assert.True(original.Enabled);
    }

    [Fact]
    public void PreviewAndFilteredPagingGuardAgainstStaleUpdates()
    {
        LogRule[] source = [new() { Name = "x", Keyword = "x" }, new() { Name = "X", Mode = LogRuleMatchMode.Hex, Keyword = "AA" }];
        var token = TestContext.Current.CancellationToken;
        var first = Args(AutomationRuleLibrary.Page(source, Args(new { limit = 1 }), token));
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        var revision = first.String("revision");
        var hex = Args(AutomationRuleLibrary.Page(source, Args(new { mode = "hex", enabled = true, revision }), token));
        var id = Assert.Single(hex.GetProperty("rules").EnumerateArray()).GetProperty("id").GetGuid();
        Assert.Equal(source[1].TabRuleId, id);
        Assert.Equal("rule_ambiguous", Assert.Throws<AutomationException>(() =>
            Prepare(source, """[{"op":"delete","name":"x"}]""")).Code);
        var patch = $$"""[{"op":"update","id":"{{id}}","enabled":false,"filter":true,"popup":true,"tray":true}]""";
        var preview = Prepare(source, patch, dryRun: true, revision);
        Assert.Equal(revision, preview.Revision);
        Assert.False(Args(preview.Reply(true)).GetProperty("persisted").GetBoolean());
        Assert.True(source[1].Enabled);
        var edited = Prepare(source, patch, revision: revision);
        Assert.False(edited.Shared);
        Assert.NotEqual(revision, edited.Revision);
        Assert.True(edited.Rules[1].PopupNotificationEnabled && edited.Rules[1].TrayNotificationEnabled);
        Assert.False(edited.Rules[1].Enabled);
        Assert.Equal("rule_conflict", Assert.Throws<AutomationException>(() =>
            Prepare(edited.Rules.ToArray(), patch, revision: revision)).Code);
    }

    [Fact]
    public void DuplicatesAreSkippedAndNewLinksDefaultOff()
    {
        const string add = """[{"op":"add","mode":"terminal","keyword":"WARN|FAULT","regex":true,"triggerSequence":"boot"}]""";
        var plan = Prepare([], add);
        var rule = Assert.Single(plan.Rules);
        Assert.True(rule.UseRegex);
        Assert.False(rule.Enabled);
        Assert.Equal("Boot", rule.TriggerSequenceName);
        var duplicate = Prepare([rule], add);
        Assert.False(duplicate.Changed);
        Assert.Equal("unchanged", Assert.Single(duplicate.Results).Scope);
        var clear = Prepare([rule], """[{"op":"update","name":"WARN|FAULT","triggerSequence":"","direction":"tx"}]""");
        Assert.Null(Assert.Single(clear.Rules).TriggerSequenceName);
    }

    [Fact]
    public void SamplesRespectModeDirectionAndEnabledWithoutRunningActions()
    {
        var rules = Prepare([], """
            [{"op":"add","name":"alarm","mode":"terminal","keyword":"ERR[0-9]","regex":true,"direction":"rx","highlight":false,"event":true},
             {"op":"add","name":"disabled","mode":"terminal","keyword":"ERR","enabled":false},
             {"op":"add","name":"frame","mode":"hex","keyword":"AA 55","direction":"tx"},
             {"op":"add","name":"case","mode":"terminal","keyword":"ERR","caseSensitive":true}]
            """).Rules;
        string?[] Test(string mode, string sample, string direction = "rx")
        {
            var page = Args(AutomationRuleLibrary.Page(rules, Args(new { mode, sample, direction }), TestContext.Current.CancellationToken));
            return page.GetProperty("rules").EnumerateArray().Select(r => r.String("name")).ToArray();
        }
        Assert.Equal("alarm", Assert.Single(Test("terminal", "err3")));
        Assert.Empty(Test("terminal", "err3", "tx"));
        Assert.Equal("frame", Assert.Single(Test("hex", "00aa55ff", "tx")));
        Assert.Empty(Test("hex", "AA 55"));
        Assert.Throws<AutomationException>(() => Test("hex", "invalid"));
    }

    [Fact]
    public void LargeRulesArePagedByBytesAndAStoppedBatchIsNotEvaluated()
    {
        var rules = Enumerable.Range(0, 20).Select(i =>
            new LogRule { Name = $"line {i}", Keyword = new string('x', 16_384) }).ToArray();
        var page = Args(AutomationRuleLibrary.Page(rules, Args(new { }), TestContext.Current.CancellationToken));
        Assert.InRange(page.Integer("nextOffset", 0), 1, 19);
        Assert.True(page.GetProperty("hasMore").GetBoolean());
        Assert.Throws<OperationCanceledException>(() =>
            AutomationRuleLibrary.Prepare(rules, Array.Empty<string>(), Args(new { }), new CancellationToken(true)));
    }

    [Fact]
    public async Task SavedRuleIdsAndMatchingSurviveReloadAndAStaleWindowCannotOverwrite()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "profile.json");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var service = new ProfileService();
            var profile = await service.LoadAsync(path, token);
            var peer = new ProfileService();
            var stale = await peer.LoadExistingAsync(path, token);
            var plan = Prepare([], """
                [{"op":"add","name":"温度","keyword":"temp=[0-9]+","mode":"terminal","regex":true},
                 {"op":"add","name":"packet","keyword":"AA 55","mode":"hex","event":true}]
                """);
            profile.LogRules = plan.Rules;
            await service.SaveLibraryChangeAsync(path, profile, token);
            await Assert.ThrowsAsync<ProfileConflictException>(() => peer.SaveLibraryChangeAsync(path, stale, token));
            var saved = await service.LoadExistingAsync(path, token);
            Assert.Equal(plan.Rules.Select(r => r.TabRuleId), saved.LogRules.Select(r => r.TabRuleId));
            Assert.True(LogRuleMatcher.IsMatch(LogLine.Rx("Temp=42", "Temp=42"u8.ToArray()),
                saved.HighlightRules.First(r => r.Name == "温度"), LogRuleMatchMode.Terminal, out _));
            Assert.True(LogRuleMatcher.IsMatch(LogLine.Rx("", [0xaa, 0x55], contentMode: LogRuleMatchMode.Hex),
                saved.EventRules.First(r => r.Name == "packet"), LogRuleMatchMode.Hex, out _));
            saved.LogRules.Clear();
            await service.SaveLibraryChangeAsync(path, saved, token);
            Assert.Empty((await service.LoadExistingAsync(path, token)).LogRules);
        }
        finally { root.Delete(true); }
    }
}

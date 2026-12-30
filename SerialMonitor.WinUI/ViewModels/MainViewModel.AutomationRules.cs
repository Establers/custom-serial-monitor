using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private async Task<object> InvokeRuleAutomationOnUiAsync(string operation, JsonElement args, CancellationToken token)
    {
        var snapshot = LogRules.Select(r => r.Clone()).ToArray();
        if (operation == "rule_list")
        {
            var page = await Task.Run(() => AutomationRuleLibrary.Page(snapshot, args, token), token);
            PluginControl.Access.Demand(operation);
            return page;
        }

        EnsureAutomationLibraryReservation();
        var triggerNames = CommandSequences.Where(CommandSequenceTriggerPolicy.CanUseAsTrigger).Select(s => s.Name).ToArray();
        var revision = TabGroup?.Revision;
        var plan = await Task.Run(() => AutomationRuleLibrary.Prepare(snapshot, triggerNames, args, token), token);
        token.ThrowIfCancellationRequested();
        PluginControl.Access.Demand(operation);
        EnsureAutomationLibraryReservation();
        if (IsShuttingDown) throw new AutomationException("shutting_down", "The GUI is shutting down.");
        if (revision != TabGroup?.Revision || !RulesUnchanged())
            throw new AutomationException("rule_conflict", "Rules or sequences changed while validating. Review rule list again.");
        var dryRun = args.TryGetProperty("dryRun", out var flag) && flag.GetBoolean();
        if (dryRun || !plan.Changed) return plan.Reply(dryRun);

        var profile = CreateProfileFromCurrentState();
        profile.LogRules = plan.Rules.Select(r => r.Clone()).ToList();
        await PersistAutomationLibraryAsync(profile, operation, args, token);
        // Publication succeeded. Cancellation can no longer roll it back.
        if (!RulesUnchanged())
            throw new AutomationException("rule_conflict", "Rules were saved but another edit reached the GUI during commit. Review the profile and current rules before retrying.");

        var selected = SelectedLogRule?.TabRuleId;
        LogRules.Clear();
        foreach (var rule in plan.Rules) LogRules.Add(rule);
        SelectedLogRule = LogRules.FirstOrDefault(r => r.TabRuleId == selected) ?? LogRules.FirstOrDefault();
        if (!plan.Shared)
        {
            SerialTab?.CaptureRuleOptions(LogRules);
            if (plan.Results.Any(r => r.Scope == "tab" && LogRules.Any(rule =>
                rule.TabRuleId == r.Id && rule.TriggerSequenceName is not null))) AutoTriggersArmed = false;
        }
        ApplyLogRuleChanges($"AI/CLI saved log rules ({LogRules.Count})", publish: plan.Shared);
        return plan.Reply(false);

        bool RulesUnchanged() => snapshot.Length == LogRules.Count && snapshot.Zip(LogRules).All(pair =>
            pair.First.TabRuleId == pair.Second.TabRuleId && AutomationRuleLibrary.SameSettings(pair.First, pair.Second));
    }

    private void VerifyLibraryConnection(JsonElement args)
    {
        var state = AutomationState();
        if (!state.Connected || !IsConnected || args.String("instanceId", state.InstanceId) != state.InstanceId ||
            !string.Equals(state.Port, args.String("port"), StringComparison.OrdinalIgnoreCase))
            throw new AutomationException("session_mismatch", "The selected serial connection changed.");
        AutomationArguments.CheckSession(args, state.SessionGeneration);
    }

    private async Task PersistAutomationLibraryAsync(AppProfile profile, string operation, JsonElement args, CancellationToken token)
    {
        var session = CancellationToken.None;
        if (args.TryGetProperty("sessionGeneration", out _))
        {
            VerifyLibraryConnection(args);
            session = _connectionCancellation?.Token ?? throw new AutomationException("session_mismatch", "Connection ended.");
        }
        using var write = CancellationTokenSource.CreateLinkedTokenSource(token, session);
        try
        {
            if (TabGroup is { } group)
            {
                group.PendingLibraryWrite = write;
                group.SetLibraryWritePending(true);
                profile = group.Compose(this, profile);
            }
            await Task.Run(() => _profileService.SaveLibraryChangeAsync(CurrentProfilePath, profile, write.Token), write.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && write.IsCancellationRequested)
        {
            PluginControl.Access.Demand(operation);
            if (session.IsCancellationRequested)
                throw new AutomationException("session_mismatch", "Connection ended while saving.");
            throw new AutomationException(operation == "rule_apply" ? "rule_conflict" : "command_conflict",
                "Another library edit interrupted the save. Review the list again.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (operation == "rule_apply") RecordRuleEditError("AI/CLI: " + ex.Message);
            else RecordCommandEditError("AI/CLI: " + ex.Message);
            throw new AutomationException(ex is ProfileConflictException ? "profile_conflict" : "persistence_failed",
                "Changes were not saved. " + ex.Message);
        }
        finally
        {
            if (TabGroup is { } group)
            {
                group.PendingLibraryWrite = null;
                group.SetLibraryWritePending(false);
            }
            RefreshProfileProperties();
        }
    }
}

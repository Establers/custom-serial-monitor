using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    internal void ReportRuleTransferError(Exception error) => RecordRuleEditError(error.Message);

    internal async Task<bool> ImportLogRulesAsync(IReadOnlyList<LogRule> rules, CancellationToken token = default)
    {
        // Only use a private snapshot on the worker. The dialog normally warmed
        // the regex cache during decoding, but a cold batch must also be safe.
        var snapshot = rules.Select(rule => rule.Clone()).ToArray();
        var validationError = await Task.Run(() =>
        {
            foreach (var rule in snapshot)
            {
                token.ThrowIfCancellationRequested();
                if (!LogRuleValidation.TryValidatePattern(rule, out var error)) return error;
            }
            return null;
        }, token);
        token.ThrowIfCancellationRequested();
        if (IsShuttingDown) return false;
        if (validationError is not null)
        {
            RecordRuleEditError(validationError);
            return false;
        }

        // Merge against the current library in case another tab changed it.
        var normalized = new List<LogRule>(snapshot.Length);
        foreach (var rule in snapshot)
        {
            TryNormalizeLogRule(rule, out var item, out _, validatePattern: false);
            normalized.Add(item);
        }
        var plan = LogRuleTransfer.PrepareImport(LogRules, normalized);
        foreach (var rule in plan.Added) LogRules.Add(rule);
        var status = UiText.Format("RulesImportedStatus", "Imported {0} rules; skipped {1} duplicates; {2} sequence-trigger rules kept disabled.", plan.Added.Count, plan.Duplicates, plan.DisabledTriggers);
        if (plan.Added.Count > 0)
        {
            SelectedLogRule = plan.Added[0];
            ApplyLogRuleChanges(status);
        }
        else RecordRuleEditStatus(status);
        return true;
    }
}

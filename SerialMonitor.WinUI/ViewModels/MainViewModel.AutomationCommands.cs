using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private async Task<object> InvokeQuickAutomationOnUiAsync(string operation, JsonElement args, CancellationToken token)
    {
        var snapshot = Commands.SavedCommands.Select(CloneTxCommand).ToArray();
        var mode = SelectedTxSendMode;
        var ending = SelectedTxLineEnding;
        var library = new AutomationQuickCommands(snapshot, mode, ending);
        if (operation == "list_commands")
        {
            var page = await Task.Run(() => library.Page(args, token), token);
            PluginControl?.Access.Demand(operation);
            return page;
        }
        if (operation == "command_run")
        {
            var command = await Task.Run(() => library.Resolve(args, token), token);
            EnsureCurrent();
            return command;
        }

        EnsureAutomationLibraryReservation();
        var plan = await Task.Run(() => library.Prepare(args, token), token);
        EnsureCurrent();
        EnsureAutomationLibraryReservation();
        if (!plan.Save) return plan.Reply();

        var profile = CreateProfileFromCurrentState();
        profile.SavedCommands = plan.Commands.Select(CloneTxCommand).ToList();
        await PersistAutomationLibraryAsync(profile, operation, args, token);
        if (!CommandsUnchanged())
            throw new AutomationException("command_conflict", "Commands were saved but another GUI edit arrived during commit. Review the profile and quick list.");
        var selected = SelectedSavedCommand?.LibraryId;
        Commands.SavedCommands.Clear();
        foreach (var command in plan.Commands) Commands.SavedCommands.Add(command);
        SelectedSavedCommand = Commands.SavedCommands.FirstOrDefault(c => c.LibraryId == selected) ?? Commands.SavedCommands.FirstOrDefault();
        ApplySavedCommandChanges($"AI/CLI saved quick commands ({Commands.SavedCommands.Count})");
        return plan.Reply();

        bool CommandsUnchanged() => snapshot.Length == Commands.SavedCommands.Count &&
            snapshot.Zip(Commands.SavedCommands).All(pair => pair.First.LibraryId == pair.Second.LibraryId &&
                AutomationQuickCommands.Same(pair.First, pair.Second));

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            PluginControl.Access.Demand(operation);
            if (IsShuttingDown) throw new AutomationException("shutting_down", "The GUI is shutting down.");
            if (mode != SelectedTxSendMode || ending != SelectedTxLineEnding || !CommandsUnchanged())
                throw new AutomationException("command_conflict", "Quick commands or TX settings changed. Review quick list again.");
        }
    }
}

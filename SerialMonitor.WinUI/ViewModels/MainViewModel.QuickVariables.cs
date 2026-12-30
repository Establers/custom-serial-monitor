using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed record QuickCommandPrompt(string Name, string Port, TxLineEndingMode Ending, QuickCommandTemplate Template);

public sealed partial class MainViewModel
{
    internal Func<QuickCommandPrompt, Task<string[]?>>? PromptQuickCommandAsync { get; set; }
    internal Func<string, Task>? ShowQuickCommandErrorAsync { get; set; }
    private bool _quickPromptActive;

    private Task WarnQuickCommandAsync(string message)
    {
        StatusText = message;
        return ShowQuickCommandErrorAsync?.Invoke(message) ?? Task.CompletedTask;
    }

    // Both shortcuts and buttons enter on the UI thread. Never enqueue a second
    // prompt, keep the transport free during entry, and re-check after dismissal.
    internal async Task SendQuickCommandAsync(TxCommand command, CancellationToken cancellationToken = default)
    {
        if (_quickPromptActive || IsShuttingDown) return;
        SelectedSavedCommand = command;
        if (!command.UseVariables)
        {
            await SendCommandAsync(command, addToHistory: true, cancellationToken: cancellationToken);
            return;
        }

        if (!CanSendManualTx || PromptQuickCommandAsync is not { } prompt || !Commands.SavedCommands.Contains(command))
            return;
        _quickPromptActive = true;
        try
        {
            var snapshot = CloneTxCommand(command);
            var mode = snapshot.TxMode ?? SelectedTxSendMode;
            var ending = mode == TxSendMode.Hex ? TxLineEndingMode.None : snapshot.LineEndingMode ?? SelectedTxLineEnding;
            var port = SelectedActualPortName;
            var session = _serialService.ReceiveSessionGeneration;
            if (!QuickCommandTemplate.TryParse(snapshot.CommandText, mode, out var template, out var error))
            {
                await WarnQuickCommandAsync(QuickVariableText.Error(error));
                return;
            }

            var values = await prompt(new(snapshot.Name, port, ending, template!));
            if (values is null || IsShuttingDown || cancellationToken.IsCancellationRequested) return;
            if (!CanSendManualTx || PromptQuickCommandAsync != prompt || port != SelectedActualPortName ||
                session != _serialService.ReceiveSessionGeneration || !Commands.SavedCommands.Contains(command) ||
                command.LibraryId != snapshot.LibraryId || !AutomationQuickCommands.Same(snapshot, command) ||
                mode != (snapshot.TxMode ?? SelectedTxSendMode) ||
                mode != TxSendMode.Hex && ending != (snapshot.LineEndingMode ?? SelectedTxLineEnding))
            {
                await WarnQuickCommandAsync(UiText.Get("QuickVariablesStale", "Command or connection changed. Nothing was sent."));
                return;
            }
            if (!template!.TryExpand(values, out var text, out error))
            {
                await WarnQuickCommandAsync(QuickVariableText.Error(error));
                return;
            }
            // Never mutate the shared command or store the expanded values as a reusable history entry.
            var resolved = new TxCommand(snapshot.Name, text) { TxMode = mode, LineEndingMode = ending };
            await SendCommandCoreAsync(resolved, false, mode, cancellationToken, isAutomation: false,
                preserveWhitespace: false, isSequence: false, expectedSession: session);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || IsShuttingDown) { }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("QuickCommand.Input", ex);
            if (!IsShuttingDown) StatusText = UiText.Get("QuickVariablesFailed", "Quick command failed. Check the TX log.");
        }
        finally { _quickPromptActive = false; }
    }
}

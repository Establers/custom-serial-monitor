using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private bool ValidateSequenceTarget(CommandSequence sequence, CommandSequenceStep? step = null)
    {
        if (IsCurrentSequenceTarget(CommandSequences, SelectedCommandSequence, SelectedCommandSequenceStep, sequence, step))
            return true;

        RecordSequenceError(UiText.Get("SequenceTargetChanged",
            "The sequence or step changed. Nothing was applied. Select the target again."));
        return false;
    }

    internal static bool IsCurrentSequenceTarget(ICollection<CommandSequence> sequences,
        CommandSequence? selected, CommandSequenceStep? selectedStep, CommandSequence sequence, CommandSequenceStep? step) =>
        ReferenceEquals(selected, sequence) && sequences.Contains(sequence) &&
        (step is null || (ReferenceEquals(selectedStep, step) && sequence.Steps.Contains(step)));

    public TxSendMode GetSequenceStepInputMode(CommandSequenceStep? before = null)
    {
        var mode = SelectedTxSendMode;
        if (SelectedCommandSequence is null) return mode;
        foreach (var step in SelectedCommandSequence.Steps)
        {
            if (ReferenceEquals(step, before)) break;
            if (step.IsEnabled && step.Kind == CommandSequenceStepKind.Tx) mode = step.TxMode ?? SelectedTxSendMode;
        }
        return mode;
    }

    private SequenceExecutionControl? _sequenceExecutionControl;
    private bool _resumingSequence;

    public AsyncRelayCommand ToggleCommandSequenceCommand { get; private set; } = null!;

    private bool CanControlGuiSequence => IsSequenceRunning && _sequenceExecutionControl is not null &&
        _sequenceCancellation?.IsCancellationRequested == false;

    private bool SequenceLocksInput => IsSequenceRunning &&
        (!CanControlGuiSequence || !_sequenceExecutionControl!.IsPaused || _resumingSequence);

    public string SequenceRunButtonGlyph => IsSequenceRunning && _sequenceExecutionControl?.IsPauseRequested != true
        ? "\uE769" : "\uE768";

    public string SequenceRunButtonToolTip => !IsSequenceRunning
        ? UiText.Get("SequenceStartAction", "Run sequence")
        : _sequenceExecutionControl?.IsPauseRequested == true
            ? _sequenceExecutionControl.IsPaused
                ? UiText.Get("SequenceResumeAction", "Resume sequence")
                : UiText.Get("SequencePausePendingAction", "Cancel pause and continue sequence")
            : UiText.Get("SequencePauseAction", "Pause the current wait and enable manual TX after any active send finishes");

    public int SelectedCommandSequenceEnabledStepCount => SelectedCommandSequence?.Steps.Count(step => step.IsEnabled) ?? 0;

    private void InitializeSequenceDebugCommands()
    {
        ToggleCommandSequenceCommand = new AsyncRelayCommand(async () =>
        {
            if (!IsSequenceRunning)
            {
                // The run command owns the long-running operation. Keeping this
                // toggle command short lets the same button pause an active run.
                RunCommandSequenceCommand.Execute(null);
            }
            else if (CanControlGuiSequence)
            {
                var control = _sequenceExecutionControl!;
                if (control.IsPaused)
                {
                    await ResumeSequenceAsync(control, _sequenceCancellation!.Token);
                }
                else if (control.IsPauseRequested)
                {
                    control.Resume();
                    RecordSequenceStatus("Sequence pause canceled.");
                }
                else
                {
                    control.Pause();
                    RecordSequenceStatus(control.IsPaused ? "Sequence paused. Manual TX is available." : "Sequence pause requested.");
                }
            }
        }, () => IsSequenceRunning
            ? CanControlGuiSequence && (!_sequenceExecutionControl!.IsPaused || _activeGuiSends == 0)
            : RunCommandSequenceCommand.CanExecute(null));
        // The run command finishes after IsSequenceRunning is cleared. Propagate
        // its final CanExecute change so the start button becomes available again.
        RunCommandSequenceCommand.CanExecuteChanged += (_, _) => ToggleCommandSequenceCommand.NotifyCanExecuteChanged();
    }

    private async Task ResumeSequenceAsync(SequenceExecutionControl control, CancellationToken token)
    {
        // Close both input paths before draining accepted terminal keys. The
        // sequence clock and RX observation stay frozen throughout the drain.
        _resumingSequence = true;
        try
        {
            NotifySequenceInputChanged();
            await _terminalInputCleanup.WaitAsync(token);
            await PrepareTerminalInputForSequenceAsync(token);
            if (token.IsCancellationRequested || control != _sequenceExecutionControl || !control.IsPaused) return;
            control.Resume();
            RecordSequenceStatus("Sequence resumed.");
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && control == _sequenceExecutionControl)
                RecordSequenceStatus($"Sequence remains paused. {ex.Message}");
        }
        finally
        {
            _resumingSequence = false;
            NotifySequenceInputChanged();
        }
    }

    private void NotifySequenceInputChanged()
    {
        OnPropertyChanged(nameof(CanSendManualTx));
        SendCommand.NotifyCanExecuteChanged();
        SendSavedCommandCommand.NotifyCanExecuteChanged();
    }

    private void OnSequenceExecutionControlChanged()
    {
        RunOnUiThread(() =>
        {
            if (!CanControlGuiSequence) return;
            _sequenceRunSession?.SetPhase(_sequenceExecutionControl!.IsPaused ? "paused" :
                _sequenceExecutionControl.IsPauseRequested ? "pausing" : "running");
            NotifySequenceInputChanged();
            RefreshSequenceTxActivity();
            NotifySequenceDebugCommandStates();
        });
    }

    private void NotifySequenceDebugCommandStates()
    {
        OnPropertyChanged(nameof(SequenceRunButtonGlyph));
        OnPropertyChanged(nameof(SequenceRunButtonToolTip));
        OnPropertyChanged(nameof(SelectedCommandSequenceEnabledStepCount));
        OnPropertyChanged(nameof(SequenceRuntimeStateText));
        OnPropertyChanged(nameof(SequenceStatusText));
        ToggleCommandSequenceCommand?.NotifyCanExecuteChanged();
    }

    public bool SetCommandSequenceStepEnabled(CommandSequenceStep step, bool enabled)
    {
        if (!EnsureCanEditCommandSequences("Change sequence step") ||
            SelectedCommandSequence?.Steps.Contains(step) != true)
            return false;
        // Two-way binding may have already assigned this value before Click.
        step.IsEnabled = enabled;
        ApplyCommandSequenceChanges($"{(enabled ? "Enabled" : "Disabled")} sequence step: {step.DisplayName}");
        return true;
    }

    public bool DuplicateSelectedCommandSequenceStep()
    {
        if (!EnsureCanEditCommandSequences("Duplicate sequence step") ||
            SelectedCommandSequence is not { } sequence || SelectedCommandSequenceStep is not { } selected)
            return false;
        var index = sequence.Steps.IndexOf(selected);
        if (index < 0) return false;
        var copy = CloneCommandSequenceStep(selected);
        sequence.Steps.Insert(index + 1, copy);
        SelectedCommandSequenceStep = copy;
        ApplyCommandSequenceChanges($"Duplicated sequence step: {copy.DisplayName}");
        return true;
    }

    public bool CompleteCommandSequenceStepReorder(CommandSequence sequence, CommandSequenceStep step, int originalIndex)
    {
        // ListView's built-in reordering has already moved the item in Steps.
        // Commit once after the drop so numbering and editor state stay in sync.
        if (!ReferenceEquals(SelectedCommandSequence, sequence) || originalIndex < 0 ||
            originalIndex >= sequence.Steps.Count)
            return false;
        var index = sequence.Steps.IndexOf(step);
        if (index < 0 || index == originalIndex || !EnsureCanEditCommandSequences("Move sequence step"))
            return false;

        SelectedCommandSequenceStep = step;
        ApplyCommandSequenceChanges($"Moved sequence step: {step.DisplayName}");
        return true;
    }

    public bool DuplicateSelectedCommandSequence()
    {
        if (!EnsureCanEditCommandSequences("Duplicate sequence") || SelectedCommandSequence is not { } selected)
            return false;
        var copy = CloneCommandSequence(selected);
        var stem = selected.Name + " (copy)";
        copy.Name = stem;
        var suffix = 2;
        while (CommandSequences.Any(existing => string.Equals(existing.Name, copy.Name, StringComparison.OrdinalIgnoreCase)))
            copy.Name = $"{stem} {suffix++}";
        return AddCommandSequence(copy);
    }
}

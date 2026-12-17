using System.Collections.ObjectModel;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// The GUI keeps its existing profile format. Automation snapshots resolve all
// inherited TX settings once, before execution, so a later selection cannot
// change the bytes in a running sequence.
internal static class AutomationSequenceMapper
{
    public static AutomationSequenceDefinition Snapshot(CommandSequence sequence, TxSendMode mode, TxLineEndingMode ending)
    {
        var previous = mode;
        var steps = new List<AutomationSequenceStep>();
        foreach (var step in sequence.Steps.Where(step => step.IsEnabled))
        {
            EnsureSupported(step);
            if (step.Kind == CommandSequenceStepKind.RxCheck)
            {
                steps.Add(AutomationSequenceStep.RxCheck(step.Name, step.CommandText,
                    (step.TxMode ?? previous) == TxSendMode.Hex ? "hex" : "text", step.DelayAfterMs, step.DelayAfterMatchMs));
                continue;
            }
            previous = step.TxMode ?? mode;
            steps.Add(new(step.Name, step.CommandText, previous == TxSendMode.Hex ? "hex" : "text",
                (step.LineEndingMode ?? ending).ToString().ToLowerInvariant(), step.CaptureMs, step.DelayAfterMs, step.Expect));
        }
        return new(sequence.Name, sequence.RepeatCount, steps.ToArray());
    }

    private static void EnsureSupported(CommandSequenceStep step)
    {
        if (!Enum.IsDefined(step.Kind) || step.ResponseCheck is not null ||
            step.TxMode is { } mode && !Enum.IsDefined(mode) ||
            step.LineEndingMode is { } ending && !Enum.IsDefined(ending) ||
            step.Kind == CommandSequenceStepKind.Tx && step.DelayAfterMatchMs.HasValue ||
            step.Kind == CommandSequenceStepKind.RxCheck && step.Expect is not null)
            throw new AutomationException("unsupported_sequence_feature", "Unsupported step settings or attached ResponseCheck. Review the sequence in the GUI.");
    }

    public static void EnsureCanOverwrite(CommandSequence existing, AutomationSequenceDefinition replacement)
    {
        // A snapshot omits disabled rows and GUI annotations. An older client
        // also cannot express RX checks. Never erase them on a round trip.
        for (var index = 0; index < existing.Steps.Count; index++)
        {
            var step = existing.Steps[index];
            EnsureSupported(step);
            if (!step.IsEnabled || !string.IsNullOrEmpty(step.Comment) ||
                step.Kind == CommandSequenceStepKind.RxCheck && step.CaptureMs != 2000)
                throw new AutomationException("unsupported_sequence_feature", "The existing sequence contains GUI-only metadata. Edit it in the GUI or save under another name.");

            // Get resolves Global settings for the selected tab. Storing those values would
            // silently change other tabs' bytes. Only RX can express inheritance on the wire.
            var losesInheritance = step.Kind == CommandSequenceStepKind.Tx
                ? step.TxMode is null || step.LineEndingMode is null
                : step.TxMode is null && (index >= replacement.Steps.Count ||
                    replacement.Steps[index] is not { IsRxCheck: true, TxMode: null });
            if (losesInheritance)
                throw new AutomationException("unsupported_sequence_feature",
                    $"Step {index + 1} inherits its mode or line ending. Overwriting would change shared settings across tabs. Edit in the GUI or save under another name.");
        }
        if (existing.Steps.Count(step => step.Kind == CommandSequenceStepKind.RxCheck) > replacement.Steps.Count(step => step.IsRxCheck))
            throw new AutomationException("unsupported_sequence_feature", "This replacement would remove RX Check steps. Edit it in the GUI or save under another name.");
    }

    public static CommandSequence Create(AutomationSequenceDefinition definition) => new()
    {
        Name = definition.Name,
        RepeatCount = definition.RepeatCount,
        Steps = new ObservableCollection<CommandSequenceStep>(definition.Steps.Select((step, index) => new CommandSequenceStep
        {
            Name = step.Name,
            Kind = step.IsRxCheck ? CommandSequenceStepKind.RxCheck : CommandSequenceStepKind.Tx,
            CommandText = step.IsRxCheck ? step.RxPattern! : step.Command!,
            TxMode = step.TxMode switch { "hex" => TxSendMode.Hex, "text" => TxSendMode.Terminal, _ => null },
            LineEndingMode = Enum.Parse<TxLineEndingMode>(step.LineEnding, ignoreCase: true),
            CaptureMs = step.IsRxCheck ? 2000 : step.CaptureMs,
            DelayAfterMs = step.DelayAfterMs,
            DelayAfterMatchMs = step.DelayAfterMatchMs,
            Expect = step.Expect,
            StepNumber = index + 1
        }))
    };
}

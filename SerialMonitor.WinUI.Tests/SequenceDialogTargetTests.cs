using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SequenceDialogTargetTests
{
    [Fact]
    public void SequenceDialogsRejectReselectionDeletionAndSameNameReplacement()
    {
        var a = new CommandSequence { Name = "A" };
        var b = new CommandSequence { Name = "B" };
        var replacement = new CommandSequence { Name = a.Name };
        Assert.True(MainViewModel.IsCurrentSequenceTarget([a, b], a, null, a, null));
        Assert.False(MainViewModel.IsCurrentSequenceTarget([a, b], b, null, a, null));
        Assert.False(MainViewModel.IsCurrentSequenceTarget([b], a, null, a, null));
        Assert.False(MainViewModel.IsCurrentSequenceTarget([replacement], replacement, null, a, null));
    }

    [Fact]
    public void StepDialogsRequireBothOriginalParentAndOriginalStep()
    {
        var step = new CommandSequenceStep();
        var other = new CommandSequenceStep();
        var a = new CommandSequence { Steps = [step, other] };
        var b = new CommandSequence { Steps = [step] };
        Assert.True(MainViewModel.IsCurrentSequenceTarget([a], a, step, a, step));
        Assert.False(MainViewModel.IsCurrentSequenceTarget([a], a, other, a, step));
        Assert.False(MainViewModel.IsCurrentSequenceTarget([a, b], b, step, a, step));
        a.Steps.Remove(step);
        Assert.False(MainViewModel.IsCurrentSequenceTarget([a], a, step, a, step));
    }
}

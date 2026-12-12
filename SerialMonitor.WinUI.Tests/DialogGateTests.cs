using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class DialogGateTests
{
    [Fact]
    public async Task OverlapDoesNotConfirmOrQueueAnotherDialogAndFailureReleasesGate()
    {
        var errors = new List<Exception>();
        var gate = new DialogGate(errors.Add);
        var pending = new TaskCompletionSource<ContentDialogResult>();
        var first = gate.ShowAsync(() => pending.Task);
        var calls = 0;
        Task<ContentDialogResult> Confirm() { calls++; return Task.FromResult(ContentDialogResult.Primary); }
        Assert.Equal(ContentDialogResult.None, await gate.ShowAsync(Confirm));
        pending.SetResult(ContentDialogResult.Secondary);
        Assert.Equal(ContentDialogResult.Secondary, await first);
        Assert.Equal(0, calls);
        var error = new InvalidOperationException("root closed");
        Assert.Equal(ContentDialogResult.None, await gate.ShowAsync(() => throw error));
        Assert.Same(error, Assert.Single(errors));
        Assert.Equal(ContentDialogResult.Primary, await gate.ShowAsync(Confirm));
        Assert.Equal(1, calls);
    }
}

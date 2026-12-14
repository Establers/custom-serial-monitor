using Microsoft.UI.Xaml.Controls;

namespace SerialMonitor.WinUI.Infrastructure;

// Owned by one window's UI thread. A delayed second confirmation could act
// on a different selection, so dismiss overlapping requests without queuing.
internal sealed class DialogGate(Action<Exception> report)
{
    private bool _active;
    internal bool IsActive => _active;

    internal async Task<ContentDialogResult> ShowAsync(Func<Task<ContentDialogResult>> show)
    {
        if (_active) return ContentDialogResult.None;
        _active = true;
        try { return await show(); }
        catch (Exception ex)
        {
            report(ex);
            return ContentDialogResult.None;
        }
        finally { _active = false; }
    }
}

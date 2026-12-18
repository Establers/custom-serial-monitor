using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SerialMonitor.WinUI;

// A tab owns its transport and UI. Only serial pages join SerialTabGroup
// (port ownership, log budgets, automation, Modbus and command history).
internal interface IConnectionTab
{
    FrameworkElement Page { get; }
    string TabLabel { get; }
    bool HasDialog { get; }
    Action RefreshHeader { get; set; }
    Action ReleaseHeader { get; set; }
    IReadOnlyList<string> ActiveJobs();
    void SetTabState(bool visible, bool active);
    Task ShowTabSettingsAsync();
    Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog);
    Task ShutdownTabAsync();
    void ReportError(string message);
}

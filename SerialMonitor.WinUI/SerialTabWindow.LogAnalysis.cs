using Microsoft.UI.Xaml.Automation;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services.LogAnalysis;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    internal SemaphoreSlim AnalysisSlot { get; } = new(1, 1);

    internal void OpenLogAnalysis(MainWindow source, SavedLogSource[] files, LogInterpretation mode, ProtocolKind? protocol)
    {
        if (Blocked || !_items.ContainsKey(source)) return;
        var view = new LogAnalysisTab(this, source.Model, files);
        var item = ConnectionTabItem(view);
        var caption = TabCaption();
        item.Header = caption;
        view.RefreshHeader = () =>
        {
            caption.Text = view.TabLabel;
            AutomationProperties.SetName(item, view.TabLabel);
            AppToolTipService.SetToolTip(item, files[0].Path);
            if (ReferenceEquals(_active, view)) Title = view.TabLabel + " - Serial Monitor";
        };
        AttachPage(view, item, static () => { }, null, null);
        Select(view);
        view.Start(mode, protocol);
    }
}

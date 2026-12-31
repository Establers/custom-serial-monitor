using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace SerialMonitor.WinUI.Views;

public sealed partial class LogActivityRing : UserControl
{
    private readonly UISettings _motion = new();
    private bool _requested;

    public LogActivityRing()
    {
        InitializeComponent();
        Loaded += (_, _) => StartIfRequested();
        Unloaded += (_, _) => Spin.Stop();
    }

    internal void Begin()
    {
        if (_requested) return;
        _requested = true;
        if (IsLoaded) StartIfRequested();
    }

    private void StartIfRequested()
    {
        if (_requested && _motion.AnimationsEnabled) Spin.Begin();
    }

    internal void Stop()
    {
        if (!_requested) return;
        _requested = false;
        Spin.Stop();
    }
}

using Microsoft.UI.Xaml;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public partial class App : Application
{
    private SerialTabWindow? _host;
    private MainWindow? _window;

    public App()
    {
        RuntimeDiagnostics.RecordStartup();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _host = new SerialTabWindow(view => _window = view);
            await _host.OpenAsync();
            _host.Activate();
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("App.OnLaunched", ex);
            RuntimeDiagnostics.FlushBeforeFatalExit();
            throw;
        }

        // A forced exit cannot withdraw the previous tabs. Sweep once per
        // launch, off the UI thread and after the window is available.
        try
        {
            await Task.Run(() => AutomationDiscovery.CleanupStale(
                RuntimeInstanceStorage.Current.AutomationInstancesDirectory, CancellationToken.None));
            await Task.Run(() => AutomationDiscovery.CleanupStale(
                RuntimeInstanceStorage.Current.TerminalInstancesDirectory, CancellationToken.None));
            await Task.Run(() => AutomationDiscovery.CleanupStale(
                RuntimeInstanceStorage.Current.SshTerminalInstancesDirectory, CancellationToken.None));
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Automation.DiscoveryCleanup", ex); }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        RuntimeDiagnostics.RecordError("Application.UnhandledException", args.Exception);
        RuntimeDiagnostics.FlushBeforeFatalExit();
    }

    private static void OnAppDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception exception)
        {
            RuntimeDiagnostics.RecordError("AppDomain.UnhandledException", exception);
            RuntimeDiagnostics.FlushBeforeFatalExit();
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        RuntimeDiagnostics.RecordError("TaskScheduler.UnobservedTaskException", args.Exception);
    }
}

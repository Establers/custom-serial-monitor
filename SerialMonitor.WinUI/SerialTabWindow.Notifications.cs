using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private SubclassProc? _procedure;
    private const uint WakeMessage = 0x8000 + 0x51;

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    private static void RequestWindowWake(nint hwnd, long stamp)
    {
        RuntimeDiagnostics.RecordDispatch(stamp, "waiting for window");
        if (!PostWindowMessage(hwnd, WakeMessage, (nuint)stamp, 0))
            RuntimeDiagnostics.RecordDispatch(stamp, $"window post failed {Marshal.GetLastWin32Error()}");
    }

    private void WakeDispatcher(long stamp)
    {
        if (!Responsiveness.WindowResponded(stamp)) return;
        RuntimeDiagnostics.RecordDispatch(stamp, "window responded, waiting for priority");
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            try
            {
                if (!Responsiveness.RetryDispatch(stamp)) return;
                RuntimeDiagnostics.RecordDispatch(stamp, "priority responded, checking normal dispatch");
                if (!_closing && !_allowClose) _layout.InvalidateMeasure();
            }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Window.DispatchRetry", ex); }
        })) RuntimeDiagnostics.RecordDispatch(stamp, "priority request rejected");
    }

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    private void RegisterNotifications()
    {
        // Changed can keep reaching detached tabs. Subscribe once for the
        // window lifetime and dispatch only to pages still in the workspace.
        AppWindow.Changed += OnWindowChanged;
        Activated += OnWindowActivated;
        _procedure = OnWindowMessage;
        if (!SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _procedure, 1, 0))
            _procedure = null;
    }

    private void UnregisterNotifications()
    {
        Activated -= OnWindowActivated;
        AppWindow.Changed -= OnWindowChanged;
        if (_procedure is not null)
            RemoveWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _procedure, 1);
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) =>
        NotifySerialPages(null);

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args) =>
        NotifySerialPages(args.WindowActivationState);

    private void NotifySerialPages(WindowActivationState? activation)
    {
        if (_allowClose) return;
        var minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        foreach (var tab in _items.Keys)
            if (tab is MainWindow page) page.OnWindowStateChanged(minimized, activation);
    }

    private nint OnWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == ExitContinuation)
        {
            _exitContext?.Resume();
            return 0;
        }
        if (message == 0x0010 && !_allowClose && Responsiveness?.DispatchStalled == true) // WM_CLOSE
        {
            try { _ = ShutdownWindowAsync(); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Window.StalledClose", ex); }
            return 0;
        }
        if (message == WakeMessage)
        {
            try { WakeDispatcher((long)wParam); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Window.Wake", ex); }
            return 0;
        }
        if (DeferWindowMove(hwnd, message, lParam)) return 0;
        if (message == WindowsTrayNotifier.CallbackMessage && (lParam & 0xffff) == 0x405) // NIN_BALLOONUSERCLICK
        {
            var icon = (uint)(lParam >> 16) & 0xffff;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!Blocked && _items.Keys.OfType<MainWindow>().FirstOrDefault(v => v.NotificationId == icon) is { } view)
                {
                    Select(view);
                    Activate();
                }
            });
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }
}

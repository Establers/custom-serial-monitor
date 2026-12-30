using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private SubclassProc? _procedure;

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
        SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _procedure, 1, 0);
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

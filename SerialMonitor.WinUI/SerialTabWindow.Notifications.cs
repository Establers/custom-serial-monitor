using System.Runtime.InteropServices;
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
        _procedure = OnTrayMessage;
        SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _procedure, 1, 0);
    }

    private void UnregisterNotifications()
    {
        if (_procedure is not null)
            RemoveWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), _procedure, 1);
    }

    private nint OnTrayMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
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

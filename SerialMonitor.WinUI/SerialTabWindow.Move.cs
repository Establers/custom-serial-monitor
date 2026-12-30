using System.Runtime.InteropServices;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private const uint WmWindowPosChanged = 0x0047;
    private bool _inMoveSize;
    private bool _moveRequested;
    private WindowPosition? _pendingMove;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;

        public readonly bool IsMoveOnly
        {
            get
            {
                const uint noSize = 0x01, noMove = 0x02, noZOrder = 0x04;
                const uint frameChanged = 0x20, show = 0x40, hide = 0x80;
                return (Flags & (noSize | noMove | noZOrder | frameChanged | show | hide)) == (noSize | noZOrder);
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendPosition(nint hwnd, uint message, nuint wParam, ref WindowPosition position);

    // Windows has already moved the HWND. Running WinUI's full position-change
    // path for every intermediate pixel competes with live WebView2 updates.
    // Keep one value copy (the native pointer expires on return) and deliver
    // the final notification synchronously before leaving the move loop.
    private bool DeferWindowMove(nint hwnd, uint message, nint lParam)
    {
        switch (message)
        {
            case 0x0231: // WM_ENTERSIZEMOVE
                _inMoveSize = true;
                break;
            case 0x0216 when _inMoveSize: // WM_MOVING, never WM_SIZING
                _moveRequested = true;
                break;
            case WmWindowPosChanged when _inMoveSize:
                // A resize, snap or unrelated position change supersedes the
                // saved rectangle and must reach the framework immediately.
                _pendingMove = null;
                if (!_moveRequested) break;
                _moveRequested = false;
                if (lParam == 0) break;
                var position = Marshal.PtrToStructure<WindowPosition>(lParam);
                if (position.Window != hwnd || !position.IsMoveOnly) break;
                _pendingMove = position;
                return true;
            case 0x0232: // WM_EXITSIZEMOVE
            case 0x001F: // WM_CANCELMODE
            case 0x02E0: // WM_DPICHANGED
                _inMoveSize = _moveRequested = false;
                if (_pendingMove is { } last)
                {
                    _pendingMove = null;
                    SendPosition(hwnd, WmWindowPosChanged, 0, ref last);
                }
                break;
        }
        return false;
    }
}

using System.Drawing;
using System.Runtime.InteropServices;

namespace SerialMonitor.WinUI;

// WinUI routes the gesture as pointer input. OLE waits for classic mouse
// messages in the drag STA's own queue. Forward only this gesture to that
// queue, including screen coordinates (also on monitors left of the primary).
internal sealed class ShellDragPointer : IDisposable
{
    private const int MouseMove = 0x200, LeftButtonUp = 0x202;
    private readonly uint _thread = GetCurrentThreadId();
    private readonly bool _swapped = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0;
    private bool PrimaryDown => KeyState(_swapped ? 2 : 1) < 0;
    private bool SecondaryDown => KeyState(_swapped ? 1 : 2) < 0;
    private readonly object _gate = new();
    private Timer? _timer;
    private Point _position;

    internal bool Start(CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || !PrimaryDown || !GetCursorPos(out _position)) return false;
        if (!Send(MouseMove, 1)) return false;
        _timer = new Timer(_ => Update(cancel), null, 12, 12);
        return true;
    }

    private void Update(CancellationToken cancel)
    {
        lock (_gate)
        {
            if (_timer is null) return;
            // The focused XAML element may be outside the file panel. OLE is
            // running on another thread and does not receive its Escape key.
            if (cancel.IsCancellationRequested || !GetCursorPos(out var point) || SecondaryDown || KeyState(0x1b) < 0)
            {
                Send(MouseMove, 2); // Cancel instead of dropping at a stale location.
                Dispose();
                return;
            }
            if (point != _position)
            {
                _position = point;
                if (!Send(MouseMove, 1)) return;
            }
            if (!PrimaryDown && Send(LeftButtonUp, 0)) Dispose();
        }
    }

    private bool Send(int message, int buttons) => PostThreadMessage(_thread, message, buttons,
        (_position.Y << 16) | (_position.X & 0xffff));

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")] private static extern short KeyState(int button);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint id, int message, nint buttons, nint position);
}

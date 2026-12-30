using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private const uint ExitContinuation = 0x8000 + 0x52;
    private WindowExitContext? _exitContext;

    // A stalled XAML dispatcher can leave the native HWND fully responsive.
    // Only an explicit close request uses this path, on the same UI thread.
    // Callback references stay in process. No message parameter carries code or data.
    private sealed class WindowExitContext(nint handle, DispatcherQueue dispatcher) : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _pending = new();

        internal Task Start(Func<Task> shutdown)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { return shutdown(); }
            finally { SetSynchronizationContext(previous); }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _pending.Enqueue((callback, state));
            if (PostWindowMessage(handle, ExitContinuation, 0, 0)) return;
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            RuntimeDiagnostics.RecordError("Window.PostExit", error);
            // The native queue may be full even if WinUI has since recovered.
            try { dispatcher.TryEnqueue(DispatcherQueuePriority.High, Resume); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Window.RetryExit", ex); }
        }

        internal void Resume()
        {
            if (!_pending.TryDequeue(out var work)) return;
            var previous = Current;
            SetSynchronizationContext(this);
            try { work.Callback(work.State); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Window.ResumeExit", ex); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);

    private bool ConfirmStalledClose()
    {
        if (_items.Keys.OfType<RemoteEditorTab>().Any(editor => editor.Busy))
        {
            MessageBoxW(WinRT.Interop.WindowNative.GetWindowHandle(this),
                UiText.Get("SftpEditorBusy", "Wait for the current SFTP operation to finish."), "Serial Monitor", 0x30);
            return false;
        }
        var jobs = _items.Keys.SelectMany(tab => tab.ActiveJobs().Select(job => $"{tab.TabLabel} · {job}")).ToList();
        var editors = _items.Keys.OfType<RemoteEditorTab>().Select(tab => tab.TabLabel).ToList();
        if (jobs.Count == 0 && editors.Count == 0) return true;
        var text = UiText.Get("TabStalledClose", "The window is not responding. Stop active tasks and close connections?");
        if (jobs.Count > 0) text += "\n\n" + string.Join("\n", jobs);
        if (editors.Count > 0)
            text += "\n\n" + UiText.Get("TabStalledEditors", "Unsaved edits will be lost.") + "\n" + string.Join("\n", editors);
        const uint okCancelWarningDefaultCancel = 0x131;
        return MessageBoxW(WinRT.Interop.WindowNative.GetWindowHandle(this), text,
            "Serial Monitor", okCancelWarningDefaultCancel) == 1;
    }

    private async Task ResolveStalledSaveAsync()
    {
        const uint yesNoWarningDefaultNo = 0x134;
        AppWindow.Show();
        while (_group.ExitSaveError is { } error)
        {
            var choice = MessageBoxW(WinRT.Interop.WindowNative.GetWindowHandle(this),
                UiText.Get("TabStalledSave", "Exit without saving changes? Choose No to retry.") + "\n\n" + error,
                UiText.Get("TabExitFailed", "Couldn’t save tab settings"), yesNoWarningDefaultNo);
            if (choice == 6) return;
            if (choice != 7) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await _group.RetryExitSaveAsync(timeout.Token);
        }
    }
}

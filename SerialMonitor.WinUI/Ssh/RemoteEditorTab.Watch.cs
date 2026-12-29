using Microsoft.UI.Dispatching;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    private DispatcherQueueTimer? _watch;
    private CancellationTokenSource? _checking;
    private bool _remoteChanged, _watchFailed;
    private bool CanWatch => _active && Showing && _ready && !Busy && !_file.IsReadOnly &&
        !_remoteChanged && Owner is not null && Surface.Current == this;

    private void UpdateWatch()
    {
        if (!CanWatch)
        {
            _checking?.Cancel();
            _watch?.Stop();
            if (_watch is not null && (_closed || Owner is null || _failed))
            {
                _watch.Tick -= WatchTick;
                _watch = null;
            }
            return;
        }
        if (_watch is null)
        {
            _watch = DispatcherQueue.CreateTimer();
            _watch.Interval = TimeSpan.FromSeconds(15);
            _watch.Tick += WatchTick;
        }
        if (!_watch.IsRunning) _watch.Start();
    }

    private async void WatchTick(DispatcherQueueTimer sender, object args) => await CheckDeviceAsync();

    private async Task CheckDeviceAsync()
    {
        if (!CanWatch || _checking is not null || Owner is not { } owner || HasDialog) return;
        var file = _file;
        using var check = new CancellationTokenSource();
        _checking = check;
        try
        {
            var changed = await owner.CheckEditorAsync(file, check.Token);
            if (!changed.HasValue || check.IsCancellationRequested || !CanWatch || Owner != owner || _file != file) return;
            if (!changed.Value && !_watchFailed) return;
            _remoteChanged = changed.Value;
            _watchFailed = false;
            ShowNotice(_notice);
            Update();
        }
        catch (Exception ex)
        {
            if (check.IsCancellationRequested || !CanWatch || Owner != owner || _file != file || _watchFailed) return;
            RuntimeDiagnostics.RecordError("SFTP.EditorWatch", ex);
            _watchFailed = true;
            ShowNotice(_notice);
        }
        finally { _checking = null; }
    }
}

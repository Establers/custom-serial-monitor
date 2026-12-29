using Microsoft.UI.Dispatching;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    private DispatcherQueueTimer? _watch;
    private CancellationTokenSource? _checking;
    private bool _remoteChanged, _watchFailed;
    private static string CompareDeviceLabel => UiText.Get("SftpEditorCompareDevice", "Compare with device file");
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

    private Task ShowComparisonAsync(RemoteTextFile file, string label, CancellationToken token = default)
    {
        var surface = Surface;
        var original = _file;
        var activation = _activation;
        bool Current() => _active && Showing && _ready && Surface == surface && surface.Current == this &&
            _activation == activation && _file == original && !file.IsReadOnly && !original.IsReadOnly;
        if (!Current()) return Task.CompletedTask;
        return surface.SendTextAsync(file.Text, (text, _) => !Current() ? null : new
        {
            type = "comparison", id = DocumentId,
            other = new { text, format = file.EncodingLabel, crlf = file.NewLine == "\r\n", label }
        }, token: token);
    }

    private async Task CompareDeviceAsync()
    {
        if (!_host.CanEdit(this) || !_ready || Busy || HasDialog || _file.IsReadOnly || Owner is not { } owner) return;
        var baseline = _file;
        var activation = _activation;
        using var cancel = new CancellationTokenSource();
        _operation = cancel;
        Update();
        try
        {
            // This snapshot is never a new save baseline. A conflict still
            // requires an explicit reload, with the existing discard prompt.
            var device = await owner.EditAsync((files, token) => files.ReloadTextAsync(baseline, token), false, cancel.Token);
            if (_closed || Owner != owner || _file != baseline || cancel.IsCancellationRequested) return;
            _watchFailed = false;
            _remoteChanged = !baseline.SameVersion(device);
            // An explicit read can also confirm a previously missing file
            // was restored. Keep any unresolved save warning until verified.
            if (!_unconfirmed) ReportError("");
            if (device.IsReadOnly)
                ReportError(UiText.Get("SftpCompareLarge", "The device file is too large to compare. Your edits are unchanged."));
            else if (activation == _activation)
                await ShowComparisonAsync(device, UiText.Get("SftpCompareSnapshot", "Device snapshot"), cancel.Token);
        }
        catch (FileNotFoundException)
        {
            if (_closed || Owner != owner) return;
            _remoteChanged = true;
            ReportError(UiText.Get("SftpMissingFile", "File not found in the folder."));
        }
        catch (Exception ex) { if (!_closed && Owner == owner) ShowError(ex); }
        finally
        {
            _operation = null;
            Update();
            PresentIfNeeded();
        }
    }
}

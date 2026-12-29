using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private FolderPicker Picker()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_host));
        return picker;
    }

    private async Task PickUploadFilesAsync()
    {
        var folder = _folder;
        var items = await SshUi.OpenPicker(_host).PickMultipleFilesAsync();
        if (items is { Count: > 0 } && Current(folder)) await UploadAsync(items.Select(item => item.Path).ToArray());
    }

    private async Task PickUploadFolderAsync()
    {
        var folder = _folder;
        if (await Picker().PickSingleFolderAsync() is { } local && Current(folder))
            await UploadAsync(new[] { local.Path });
    }

    private async Task PickDownloadAsync(RemoteEntry[] entries)
    {
        var folder = _folder;
        if (entries is [{ Directory: true } selected])
        {
            // The native field also accepts paths. An untrusted remote name
            // must never supply a drive, network share or parent directory.
            var suggested = selected.Name.Replace('\\', '_').Replace(':', '_');
            var destination = await DestinationPicker.PickFolderAsync(WinRT.Interop.WindowNative.GetWindowHandle(_host),
                suggested, UiText.Get("SftpDownloadFolder", "Download folder"),
                UiText.Get("SftpSaveIn", "Save in"),
                UiText.Get("SftpDownload", "Download"));
            if (destination is null || !Current(folder)) return;
            if (!SftpService.IsLocalName(destination.Name))
            {
                Message(UiText.Get("SftpInvalidFolderName", "Enter a valid Windows folder name."));
                return;
            }
            // Only the top-level local name changes. Lookups keep the remote path.
            await DownloadAsync([selected with { Name = destination.Name }], destination.Parent);
            return;
        }
        if (entries.Length > 0 && await Picker().PickSingleFolderAsync() is { } local && Current(folder))
            await DownloadAsync(entries, local.Path);
    }

    // A fast directory of tiny files must not flood the dispatcher with
    // per-file progress messages. Only the latest pending update matters.
    private Action<string, TransferProgress> BatchProgress(bool uploading, CancellationToken token)
    {
        var gate = new Lock();
        (string Name, TransferProgress Progress)? latest = null;
        string? current = null;
        Action<TransferProgress>? render = null;
        return (name, progress) =>
        {
            lock (gate)
            {
                var queued = latest.HasValue;
                latest = (name, progress);
                if (queued) return;
            }
            _queue.TryEnqueue(() =>
            {
                (string Name, TransferProgress Progress) value;
                lock (gate) { value = latest!.Value; latest = null; }
                if (_closed || token != _operation?.Token || token.IsCancellationRequested || !Transferring) return;
                if (current != value.Name) render = BeginFile(current = value.Name, uploading, token);
                render!(value.Progress);
            });
        };
    }

    private Task UploadAsync(IReadOnlyList<string> paths) => UploadToAsync(paths, _folder!.Path);

    private Task UploadToAsync(IReadOnlyList<string> paths, string directory) => RunAsync(async token =>
    {
        var progress = BatchProgress(true, token);
        TransferResult result = default;
        try
        {
            result = await Task.Run(() => _files!.UploadTreeAsync(paths, directory,
                p => ConfirmOverwriteAsync(p, token), progress, token), token);
        }
        finally
        {
            _fileVersion++;
            Transferring = false;
            UpdateButtons();
            await RefreshAfterChangeAsync(token);
        }
        Complete(result, true);
    }, transfer: true);

    private Task DownloadAsync(RemoteEntry[] entries, string directory) => RunAsync(async token =>
    {
        var progress = BatchProgress(false, token);
        var result = await Task.Run(() => _files!.DownloadTreeAsync(entries, directory,
            p => ConfirmOverwriteAsync(p, token), progress, token), token);
        Complete(result, false);
    }, transfer: true);

    private void Complete(TransferResult result, bool uploading)
    {
        _fileVersion++;
        var label = result.Skipped == 0 ? StageLabel(TransferStage.Completed, uploading) :
            UiText.Format("SftpSkipped", "{0} skipped", result.Skipped);
        Message($"{label} · {result.Completed}/{result.Completed + result.Skipped}");
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private readonly TextBlock _dragHint = new()
    {
        Text = UiText.Get("SftpDragHint", "Drag to Explorer or the desktop."),
        FontSize = 12, Opacity = .8, TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center
    };
    private CancellationTokenSource? _drag;

    private void EnableDrag()
    {
        Panel.AllowDrop = true;
        Panel.DragOver += (_, args) =>
        {
            if (!CanUpload(args.DataView)) return;
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.DragUIOverride.Caption = $"{UiText.Get("SftpUpload", "Upload")} · {_folder!.Path}";
            args.Handled = true;
        };
        Panel.Drop += ReceiveDrop;
        Panel.Unloaded += (_, _) => _drag?.Cancel();
        Panel.PreviewKeyDown += (_, args) =>
        {
            if (_drag is null || !AppShortcuts.Matches(AppShortcutAction.EditorCancel, args.Key)) return;
            _drag.Cancel();
            args.Handled = true;
        };
        _list.ContainerContentChanging += (_, args) =>
        {
            var item = args.ItemContainer;
            item.DragStarting -= StartDownload;
            item.CanDrag = !args.InRecycleQueue && _folder is { } folder &&
                args.ItemIndex < folder.Entries.Count && folder.Entries[(int)args.ItemIndex].File;
            if (item.CanDrag) item.DragStarting += StartDownload;
        };
    }

    private bool CanUpload(DataPackageView data) => _drag is null && !Busy && !_closed && ShowingCurrentPath &&
        data.Contains(StandardDataFormats.StorageItems);

    private async void ReceiveDrop(object sender, DragEventArgs args)
    {
        if (!CanUpload(args.DataView)) return;
        var deferral = args.GetDeferral();
        args.Handled = true;
        var folder = _folder;
        string[]? paths = null;
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            if (Busy || _closed || !ShowingCurrentPath || !ReferenceEquals(folder, _folder)) return;
            if (items.Count == 0 || items.Any(i => i is not StorageFile || string.IsNullOrEmpty(i.Path)))
            {
                Message(UiText.Get("SftpFileOnly", "Drop local files only."));
                return;
            }
            paths = items.Select(i => i.Path).ToArray();
            args.AcceptedOperation = DataPackageOperation.Copy;
        }
        catch (Exception ex) { Message(ex.Message); }
        finally { deferral.Complete(); }
        if (paths is not null) await UploadAsync(paths);
    }

    private async void StartDownload(UIElement sender, DragStartingEventArgs args)
    {
        // Keep WinUI's drag threshold, then hand the gesture to the shell.
        // Explorer can open a streamed StorageFile while merely hovering.
        args.Cancel = true;
        if (_drag is not null || Busy || _closed || !ShowingCurrentPath || _folder is not { } folder ||
            sender is not ListViewItem row || EntryAt(row) is not { File: true } entry) return;
        var hint = _dragHint.Text;
        using var drag = _drag = new CancellationTokenSource();
        try
        {
            _dragHint.Text = $"Esc {UiText.Get("DialogCancel", "Cancel")}    ·    ↓  {entry.Name}";
            var source = new SftpFileDrag(entry, () => PrepareCopy(entry, folder));
            var image = await ShellDragImage.CaptureAsync(row);
            if (!_closed && !Busy && ShowingCurrentPath && ReferenceEquals(folder, _folder))
                await source.StartAsync(image, drag.Token);
        }
        catch (Exception ex) { Message("SFTP · " + ex.Message); }
        finally
        {
            _drag = null;
            if (!_closed) _dragHint.Text = hint;
        }
    }

    // GetData is synchronous. Only the drag STA waits for the verified file.
    private string PrepareCopy(RemoteEntry entry, RemoteFolder folder)
    {
        if (_queue.HasThreadAccess) throw new InvalidOperationException("Synchronous file extraction is unavailable.");
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
        {
            try
            {
                if (!_closed && !Busy && ShowingCurrentPath && ReferenceEquals(folder, _folder))
                    await RunAsync(token => DownloadForDropAsync(entry, ready, token), transfer: true);
            }
            catch (Exception ex) { Message("SFTP · " + ex.Message); }
            finally { ready.TrySetCanceled(); }
        })) throw new OperationCanceledException();
        return ready.Task.GetAwaiter().GetResult();
    }

    private async Task DownloadForDropAsync(RemoteEntry entry, TaskCompletionSource<string> ready, CancellationToken token)
    {
        var report = BeginFile(entry.Name, false, token);
        var staging = await Task.Run(() => DragDownload.PrepareAsync(_files!, entry, report, token), token);
        _ = ReleaseAsync(staging);
        token.ThrowIfCancellationRequested();
        ready.TrySetResult(staging.FilePath);
        Message($"{UiText.Get("SftpDragVerified", "Verified for copying")} · {entry.Name}");
    }

    private static async Task ReleaseAsync(DragDownload staging)
    {
        await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        staging.Release();
    }
}

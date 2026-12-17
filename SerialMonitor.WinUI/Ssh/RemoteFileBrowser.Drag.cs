using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private const string DragSource = "SerialMonitor.Sftp.Source";
    private readonly string _dragId = Guid.NewGuid().ToString("N");

    private void EnableDrag()
    {
        Panel.AllowDrop = true;
        Panel.DragOver += (_, args) =>
        {
            if (!CanUpload(args.DataView)) return;
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
        };
        Panel.Drop += ReceiveDrop;
        // Use a UIElement drag deferral. ListView.DragItemsStarting has no
        // deferral and would expose a partially downloaded file to Explorer.
        _list.ContainerContentChanging += (_, args) =>
        {
            var item = args.ItemContainer;
            item.DragStarting -= StartDownload;
            item.CanDrag = !args.InRecycleQueue && _folder is { } folder &&
                args.ItemIndex < folder.Entries.Count && folder.Entries[(int)args.ItemIndex].File;
            if (item.CanDrag) item.DragStarting += StartDownload;
        };
    }

    private bool CanUpload(DataPackageView data) => !Busy && !_closed && ShowingCurrentPath &&
        data.Contains(StandardDataFormats.StorageItems) &&
        (!data.Properties.ContainsKey(DragSource) || !Equals(data.Properties[DragSource], _dragId));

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
        if (Busy || _closed || EntryAt(sender) is not { File: true } entry)
        {
            args.Cancel = true;
            return;
        }
        var deferral = args.GetDeferral();
        DragDownload? staging = null;
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "SerialMonitor.Sftp");
            staging = await Task.Run(() => new DragDownload(root, entry.Name));
            await DownloadAsync(entry, staging.Folder);
            if (_closed || !File.Exists(staging.FilePath)) { args.Cancel = true; return; }
            var file = await StorageFile.GetFileFromPathAsync(staging.FilePath);
            if (_closed) { args.Cancel = true; return; }
            args.AllowedOperations = DataPackageOperation.Copy;
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            args.Data.Properties[DragSource] = _dragId;
            args.Data.SetStorageItems(new IStorageItem[] { file }, readOnly: true);
            var completed = staging;
            void Finish(UIElement element, DropCompletedEventArgs result)
            {
                element.DropCompleted -= Finish;
                _ = ReleaseAsync(completed, result.DropResult == DataPackageOperation.Copy);
            }
            sender.DropCompleted += Finish;
            staging = null;
            Message($"{UiText.Get("SftpReadyToDrag", "Ready to copy")} · {entry.Name}");
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            Message(ex.Message);
        }
        finally
        {
            deferral.Complete();
            if (staging is not null) await Task.Run(staging.Release);
        }
    }

    private static async Task ReleaseAsync(DragDownload staging, bool copied)
    {
        // Explorer can finish a drop before its background copy has opened the source.
        if (copied) await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        await Task.Run(staging.Release).ConfigureAwait(false);
    }
}

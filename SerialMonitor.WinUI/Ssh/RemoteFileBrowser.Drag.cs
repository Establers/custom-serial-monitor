using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private readonly TextBlock _dragHint = new()
    {
        FontSize = 12, Opacity = .8, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
        Padding = new Thickness(5, 3, 5, 3)
    };
    private CancellationTokenSource? _drag;
    private FileRow? _previewRow;
    private ShellDragImage? _preview;
    private ShellDragImage? _selectionPreview;
    private int _selectionVersion;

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
            item.PointerEntered -= PreparePreview;
            item.CanDrag = !args.InRecycleQueue && args.Item is FileRow { Entry.File: true } or FileRow { Entry.Directory: true };
            if (!item.CanDrag) return;
            item.PointerEntered += PreparePreview;
            item.DragStarting += StartDownload;
        };
    }

    // Use the existing localized count for a batch, including off-screen
    // entries. Never wait on rendering or capture an entire remote list.
    private async void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        UpdateButtons();
        var version = ++_selectionVersion;
        _selectionPreview = null;
        if (_list.SelectedItems.Count < 2 || _drag is not null || _dragHint.Visibility != Visibility.Visible) return;
        var label = _dragHint.Text;
        try
        {
            await Task.Delay(50);
            if (_closed || version != _selectionVersion || !_dragHint.IsLoaded || _dragHint.Text != label) return;
            var image = await ShellDragImage.CaptureAsync(_dragHint);
            if (!_closed && version == _selectionVersion && _dragHint.Text == label) _selectionPreview = image;
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.DragPreview", ex); }
    }

    // Rendering a row can take longer than a quick drag. Cache only the last
    // hovered row, never wait for a bitmap before handing the mouse to OLE.
    private async void PreparePreview(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not ListViewItem { Content: FileRow row } item || Busy || _closed || _drag is not null) return;
        if (ReferenceEquals(row, _previewRow) && _preview is not null) return;
        _previewRow = row;
        _preview = null;
        try
        {
            await Task.Delay(50);
            if (_closed || _drag is not null || !ReferenceEquals(row, _previewRow) ||
                !item.IsLoaded || !ReferenceEquals(row, item.Content)) return;
            var image = await ShellDragImage.CaptureAsync(item);
            if (ReferenceEquals(row, _previewRow) && ReferenceEquals(row, item.Content)) _preview = image;
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.DragPreview", ex); }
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
            if (items.Count == 0 || items.Any(i => i is not (StorageFile or StorageFolder) || string.IsNullOrEmpty(i.Path)))
            {
                Message(UiText.Get("SftpFileOnly", "Drop local files or folders."));
                return;
            }
            paths = items.Select(i => i.Path).ToArray();
            args.AcceptedOperation = DataPackageOperation.Copy;
        }
        catch (Exception ex) { Message(ex.Message); }
        finally { deferral.Complete(); }
        if (paths is not null) await UploadAsync(paths);
    }

    private ShellDragImage? DragPreview(ListViewItem row, int count)
    {
        if (count > 1) return _selectionPreview;
        return ReferenceEquals(row.Content, _previewRow) ? _preview : null;
    }

    private async void StartDownload(UIElement sender, DragStartingEventArgs args)
    {
        // Keep WinUI's drag threshold, then hand the gesture to the shell.
        // Explorer can open a streamed StorageFile while merely hovering.
        args.Cancel = true;
        if (_drag is not null || Busy || _closed || !ShowingCurrentPath || _folder is not { } folder ||
            sender is not ListViewItem row || EntryAt(row) is not { } entry) return;
        var entries = Selection();
        var label = entries.Length == 1 ? entry.Name : UiText.Format("SftpSelection", "{0} selected", entries.Length);
        using var drag = _drag = new CancellationTokenSource();
        try
        {
            _dragHint.Visibility = Visibility.Visible;
            _dragHint.Text = $"Esc {UiText.Get("DialogCancel", "Cancel")}    ·    ↓  {label}";
            await using var source = new SftpFileDrag(entries, () => PrepareCopyAsync(entries, folder, drag.Token));
            var result = await source.StartAsync(DragPreview(row, entries.Length), drag.Token);
            if (_closed || Busy || !ShowingCurrentPath || !ReferenceEquals(folder, _folder)) return;
            // Download failures already have a specific error in the footer.
            if (result == SftpDropResult.HandedOff)
                Message($"{UiText.Get("SftpDragSent", "File handed off")} · {label}");
            else if (result == SftpDropResult.NotCopied)
                Message(UiText.Get("SftpDragMissed", "Copy not confirmed. Check the destination or right-click and choose Download."));
            else if (result == SftpDropResult.Cancelled)
                Message(UiText.Get("SftpCancelled", "Cancelled"));
        }
        catch (Exception ex) { Message("SFTP · " + ex.Message); }
        finally
        {
            _drag = null;
            if (!_closed) UpdateButtons();
        }
    }

    // GetData is synchronous. Only the drag STA waits for the verified file.
    private Task<DragDownload> PrepareCopyAsync(RemoteEntry[] entries, RemoteFolder folder, CancellationToken drag)
    {
        if (_queue.HasThreadAccess) throw new InvalidOperationException("Synchronous file extraction is unavailable.");
        var ready = new TaskCompletionSource<DragDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
        {
            try
            {
                if (!drag.IsCancellationRequested && !_closed && !Busy && ShowingCurrentPath && ReferenceEquals(folder, _folder))
                    await RunAsync(token => DownloadForDropAsync(entries, ready, token, drag), transfer: true);
            }
            catch (Exception ex) { Message("SFTP · " + ex.Message); }
            finally { ready.TrySetCanceled(); }
        })) throw new OperationCanceledException();
        return ready.Task;
    }

    private async Task DownloadForDropAsync(RemoteEntry[] entries, TaskCompletionSource<DragDownload> ready,
        CancellationToken operation, CancellationToken drag)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(operation, drag);
        var token = linked.Token;
        var report = BatchProgress(false, operation);
        var staging = await Task.Run(() => entries is [{ File: true } entry]
            ? DragDownload.PrepareAsync(_files!, entry, p => report(entry.Name, p), token)
            : DragDownload.PrepareTreeAsync(_files!, entries, report, token), token);
        // Ownership moves to the drag only when the verified file is published.
        if (token.IsCancellationRequested || !ready.TrySetResult(staging))
        {
            await staging.ReleaseAsync();
            throw new OperationCanceledException(token);
        }
        Message(UiText.Get("SftpDragSending", "Handing off file…"));
    }
}

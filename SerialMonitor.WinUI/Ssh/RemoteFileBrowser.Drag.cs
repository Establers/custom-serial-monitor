using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
        VerticalAlignment = VerticalAlignment.Center
    };
    private CancellationTokenSource? _drag;
    private Control? _dropTarget;
    private RemoteDrag? _remoteDrag;
    private sealed record RemoteDrag(RemoteFolder Folder, HashSet<string> Paths, SftpFileDrag Source)
    {
        public string? Destination { get; set; }
    }
    private FileRow? _previewRow;
    private ShellDragImage? _preview;

    private void EnableDrag()
    {
        Panel.AllowDrop = true;
        Panel.DragOver += PreviewDrop;
        Panel.DragLeave += (_, _) => Highlight(null);
        Panel.Drop += ReceiveDrop;
        Panel.Unloaded += (_, _) => { Highlight(null); _drag?.Cancel(); };
        Panel.PreviewKeyDown += (_, args) =>
        {
            if (_drag is null || !AppShortcuts.Matches(AppShortcutAction.EditorCancel, args.Key)) return;
            _drag.Cancel();
            args.Handled = true;
        };
        _list.ContainerContentChanging += (_, args) =>
        {
            var item = args.ItemContainer;
            if (item == _dropTarget) Highlight(null);
            item.DragStarting -= StartDrag;
            item.PointerEntered -= PreparePreview;
            item.CanDrag = !args.InRecycleQueue && args.Item is FileRow { Entry.File: true } or FileRow { Entry.Directory: true };
            if (!item.CanDrag) return;
            item.PointerEntered += PreparePreview;
            item.DragStarting += StartDrag;
        };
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

    private void Highlight(Control? target)
    {
        if (_dropTarget == target) return;
        if (_dropTarget is ListViewItem previous) VisualStateManager.GoToState(previous, "NoDropTarget", false);
        else if (_dropTarget == _parent)
        {
            _parent.ClearValue(Control.BackgroundProperty);
            _parent.ClearValue(Control.ForegroundProperty);
        }
        _dropTarget = target;
        if (target is ListViewItem row) VisualStateManager.GoToState(row, "DropTarget", false);
        else if (target == _parent)
        {
            _parent.Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
            _parent.Foreground = (Brush)Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"];
        }
    }

    private string? Destination(DragEventArgs args, out Control? target)
    {
        target = null;
        if (_folder is not { } folder || !Current(folder)) return null;
        var drag = _remoteDrag;
        if (drag is null)
        {
            if (_drag is not null || !args.DataView.Contains(StandardDataFormats.StorageItems)) return null;
        }
        else if (!ReferenceEquals(drag.Folder, folder) || _drag?.IsCancellationRequested != false) return null;

        return DestinationAt(args.GetPosition(null), drag?.Paths, out target);
    }

    // Hit test without EntryAt: hovering must never alter the source selection.
    // Only incoming files can be dropped on the current directory itself.
    private string? DestinationAt(Windows.Foundation.Point point, HashSet<string>? moving, out Control? target)
    {
        target = null;
        if (_folder is not { } folder) return null;
        foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(point, Panel))
        {
            if (element == _parent && _parent.IsEnabled)
            {
                target = _parent;
                return ParentPath(folder.Path);
            }
            if (element is ListViewItem { Content: FileRow { Entry: { Directory: true } entry } } row)
            {
                if (moving?.Contains(entry.Path) == true) return null;
                target = row;
                return entry.Path;
            }
            if (element == _list) return moving is null ? folder.Path : null;
        }
        return null;
    }

    private void PreviewDrop(object sender, DragEventArgs args)
    {
        var path = Destination(args, out var target);
        Highlight(target);
        args.Handled = true;
        // Keep the shell copy-only so Explorer can never remove the source.
        // A move is negotiated privately with this browser's own drag.
        args.AcceptedOperation = path is null ? DataPackageOperation.None : DataPackageOperation.Copy;
        if (path is null) return;
        var move = _remoteDrag is not null;
        args.DragUIOverride.IsGlyphVisible = !move;
        var action = move ? UiText.Get("SftpMove", "Move") : UiText.Get("SftpUpload", "Upload");
        args.DragUIOverride.Caption = $"{action} · {path}";
    }

    private async void ReceiveDrop(object sender, DragEventArgs args)
    {
        Highlight(null);
        args.Handled = true;
        args.AcceptedOperation = DataPackageOperation.None;
        if (Destination(args, out _) is not { } destination) return;
        if (_remoteDrag is { } drag)
        {
            // Do not extract our own OLE data. Move only after the shell drag ends.
            if (!drag.Source.TryAcceptMove()) return;
            drag.Destination = destination;
            args.AcceptedOperation = DataPackageOperation.Copy;
            return;
        }
        var deferral = args.GetDeferral();
        var folder = _folder;
        string[]? paths = null;
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            if (!Current(folder)) return;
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
        if (paths is not null) await UploadToAsync(paths, destination);
    }

    // A single row would misrepresent a batch. Use the normal shell cursor instead.
    private ShellDragImage? DragPreview(ListViewItem row, int count) =>
        count == 1 && ReferenceEquals(row.Content, _previewRow) ? _preview : null;

    private async void StartDrag(UIElement sender, DragStartingEventArgs args)
    {
        // Keep WinUI's drag threshold, then hand the gesture to the shell.
        // Explorer can open a streamed StorageFile while merely hovering.
        args.Cancel = true;
        if (_drag is not null || Busy || _closed || !ShowingCurrentPath || _folder is not { } folder ||
            sender is not ListViewItem row || EntryAt(row) is not { } entry) return;
        var entries = Selection();
        var single = entries.Length == 1;
        using var drag = _drag = new CancellationTokenSource();
        try
        {
            _selectionInfo.Visibility = Visibility.Collapsed;
            _dragHint.Visibility = Visibility.Visible;
            var cancel = $"Esc {UiText.Get("DialogCancel", "Cancel")}";
            _dragHint.Text = single ? $"{cancel}    ·    ↓  {entry.Name}" : cancel;
            await using var source = new SftpFileDrag(entries, () => PrepareCopyAsync(entries, folder, drag.Token));
            var remote = _remoteDrag = new RemoteDrag(folder, entries.Select(e => e.Path).ToHashSet(), source);
            var result = await source.StartAsync(DragPreview(row, entries.Length), drag.Token);
            if (!Current(folder)) return;
            if (result == SftpDropResult.MoveRequested && remote.Destination is { } destination && !drag.IsCancellationRequested)
            {
                await ChangeAsync(token => _files!.PasteAsync(entries, destination, true,
                    BatchProgress(true, token), token), transfer: true);
                return;
            }
            // Download failures already have a specific error in the footer.
            if (result == SftpDropResult.HandedOff)
            {
                var sent = UiText.Get("SftpDragSent", "File handed off");
                Message(single ? $"{sent} · {entry.Name}" : sent);
            }
            else if (result == SftpDropResult.NotCopied)
                Message(UiText.Get("SftpDragMissed", "Copy not confirmed. Check the destination or right-click and choose Download."));
            else if (result == SftpDropResult.Cancelled)
                Message(UiText.Get("SftpCancelled", "Cancelled"));
        }
        catch (Exception ex) { Message("SFTP · " + ex.Message); }
        finally
        {
            Highlight(null);
            _remoteDrag = null;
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

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class RemoteFileBrowser
{
    private readonly TextBox _filter = Input("SftpFilter");
    private readonly Button _newFolder = TransferButton("SftpNewFolder", "New folder", "\uE8F4");
    private readonly Button _folderUpload = TransferButton("SftpUploadFolder", "Upload folder", "\uE8B7");
    private enum SortBy { Name, Modified, Size }
    private SortBy _sort;
    private bool _descending;
    private const string RemoteFormat = "SerialMonitor.Sftp.Selection";
    private sealed record RemoteSelection(Guid Id, RemoteEntry[] Entries, bool Move);
    private RemoteSelection? _clipboard;

    private bool Current(RemoteFolder? folder) =>
        !_closed && !Busy && ShowingCurrentPath && ReferenceEquals(folder, _folder);

    private void ApplyFilter()
    {
        if (_folder is null || _closed) return;
        var query = _filter.Text.Trim();
        var items = _folder.Entries.Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        var sorted = items.OrderByDescending(e => e.Directory);
        _list.ItemsSource = (_sort switch
        {
            SortBy.Modified => _descending ? sorted.ThenByDescending(e => e.ModifiedUtc) : sorted.ThenBy(e => e.ModifiedUtc),
            SortBy.Size => _descending ? sorted.ThenByDescending(e => e.Length) : sorted.ThenBy(e => e.Length),
            _ => _descending ? sorted.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : sorted.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        }).ThenBy(e => e.Name, StringComparer.Ordinal).Select(e => new FileRow(e)).ToArray();
        UpdateButtons();
    }

    private async Task FileActionAsync(Func<Task> action)
    {
        try { if (Current(_folder) && _drag is null) await action(); }
        catch (Exception ex) { Message(ex.Message); }
    }

    private void SetSort(SortBy sort, bool descending)
    {
        (_sort, _descending) = (sort, descending);
        ApplyFilter();
    }

    private void Context(object sender, RightTappedRoutedEventArgs e)
    {
        if (!Current(_folder) || _drag is not null) return;
        e.Handled = true;
        var folder = _folder;
        var entry = EntryAt(e.OriginalSource);
        var entries = entry is null ? Array.Empty<RemoteEntry>() : Selection();
        var menu = new MenuFlyout();
        void Add(string key, string text, Func<Task> action, string? shortcut = null)
        {
            var item = new MenuFlyoutItem { Text = UiText.Get(key, text), KeyboardAcceleratorTextOverride = shortcut ?? "" };
            item.Click += async (_, _) => { if (Current(folder)) await FileActionAsync(action); };
            menu.Items.Add(item);
        }

        if (entry is not null)
        {
            if (entries.All(x => x.File || x.Directory))
            {
                Add("SftpDownload", "Download", () => PickDownloadAsync(entries));
                Add("SftpCopyItems", "Copy", () => CopyAsync(entries, false), "Ctrl+C");
                Add("SftpCut", "Cut", () => CopyAsync(entries, true), "Ctrl+X");
            }
            Add("SftpCopy", "Copy path", () =>
            {
                var data = new DataPackage();
                data.SetText(string.Join(Environment.NewLine, entries.Select(x => x.Path)));
                Clipboard.SetContent(data);
                return Task.CompletedTask;
            });
            if (entries.Length == 1) Add("SftpRename", "Rename", () => EditNameAsync(entry));
            Add("SftpDelete", "Delete", () => DeleteAsync(entries), "Del");
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        Add("SftpPaste", "Paste here", PasteAsync, "Ctrl+V");
        Add("SftpNewFolder", "New folder", NewFolderAsync);
        var sort = new MenuFlyoutSubItem { Text = UiText.Get("SftpSort", "Sort by") };
        void Option(string key, string text, bool selected, SortBy by, bool descending)
        {
            var item = new ToggleMenuFlyoutItem { Text = UiText.Get(key, text), IsChecked = selected };
            item.Click += (_, _) => { if (Current(folder)) SetSort(by, descending); };
            sort.Items.Add(item);
        }
        Option("SftpSortName", "Name", _sort == SortBy.Name, SortBy.Name, _descending);
        Option("SftpSortModified", "Date modified", _sort == SortBy.Modified, SortBy.Modified, _descending);
        Option("SftpSortSize", "Size", _sort == SortBy.Size, SortBy.Size, _descending);
        sort.Items.Add(new MenuFlyoutSeparator());
        Option("SftpSortAsc", "Ascending", !_descending, _sort, false);
        Option("SftpSortDesc", "Descending", _descending, _sort, true);
        menu.Items.Add(sort);
        menu.ShowAt(_list, e.GetPosition(_list));
    }

    private async void FileKeys(object sender, KeyRoutedEventArgs e)
    {
        if (!Current(_folder)) return;
        var cut = AppShortcuts.Matches(AppShortcutAction.SftpCut, e.Key);
        var copy = AppShortcuts.Matches(AppShortcutAction.Copy, e.Key);
        var paste = AppShortcuts.Matches(AppShortcutAction.Paste, e.Key);
        var delete = AppShortcuts.Matches(AppShortcutAction.SftpDelete, e.Key);
        if (!cut && !copy && !paste && !delete) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        var entries = Selection();
        if (paste) await FileActionAsync(PasteAsync);
        else if (entries.Length > 0)
            await FileActionAsync(() => delete ? DeleteAsync(entries) : CopyAsync(entries, cut));
    }

    private Task NewFolderAsync() => EditNameAsync(null);

    private async Task EditNameAsync(RemoteEntry? entry)
    {
        var folder = _folder!;
        var input = Input("RemoteName", entry?.Name ?? "");
        var label = entry is null ? UiText.Get("SftpNewFolder", "New folder") : UiText.Get("SftpRename", "Rename");
        var dialog = Dialog(_tab, label, input, UiText.Get("SerialTabApply", "Apply"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        void Validate() => dialog.IsPrimaryButtonEnabled = input.Text != entry?.Name &&
            !string.IsNullOrWhiteSpace(input.Text) && input.Text is not ("." or "..") &&
            !input.Text.Contains('/') && !input.Text.Any(char.IsControl);
        input.TextChanged += (_, _) => Validate();
        Validate();
        if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary || !Current(folder)) return;
        var name = input.Text;
        await ChangeAsync(token => entry is null ? _files!.CreateFolderAsync(folder.Path, name, token) :
            _files!.RenameAsync(entry, name, token));
    }

    private async Task DeleteAsync(RemoteEntry[] entries)
    {
        var folder = _folder;
        var paths = string.Join("\n", entries.Take(5).Select(x => x.Path)) + (entries.Length > 5 ? "\n…" : "");
        var title = UiText.Format("SftpDeleteCount", "Delete {0} remote items?", entries.Length);
        if (entries.Any(x => x.Directory)) paths += "\n\n" + UiText.Get("SftpDeleteTree", "All contents will be deleted.");
        var dialog = Dialog(_tab, title, new TextBlock { Text = paths, TextWrapping = TextWrapping.Wrap },
            UiText.Get("SftpDelete", "Delete"));
        if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary || !Current(folder)) return;
        await ChangeAsync(async token =>
        {
            foreach (var entry in entries) await _files!.DeleteTreeAsync(entry, token);
        });
    }

    // Only an opaque token crosses the clipboard. Never trust a clipboard path
    // as authority to move files on another connection.
    private async Task CopyAsync(RemoteEntry[] entries, bool move)
    {
        var data = await PrepareClipboardAsync(entries, move);
        if (_closed) return;
        Clipboard.SetContent(data);
        _dragHint.Text = move ? UiText.Format("SftpCutCount", "{0} cut", entries.Length)
            : UiText.Format("SftpCopyCount", "{0} copied", entries.Length);
    }

    private async Task<DataPackage> PrepareClipboardAsync(RemoteEntry[] entries, bool move)
    {
        if (entries.Any(x => !x.Directory && !x.File)) throw new IOException(UiText.Get("SftpUnsupported", "Unsupported file type."));
        var value = new RemoteSelection(Guid.NewGuid(), entries, move);
        var data = new DataPackage();
        var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(value.Id.ToByteArray());
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        data.SetData(RemoteFormat, stream);
        _clipboard = value;
        return data;
    }

    private static async Task<bool> MatchesSelectionAsync(DataPackageView data, Guid expected)
    {
        if (await data.GetDataAsync(RemoteFormat) is not IRandomAccessStream { Size: 16 } stream) return false;
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        if (await reader.LoadAsync(16) != 16) return false;
        var bytes = new byte[16];
        reader.ReadBytes(bytes);
        return expected == new Guid(bytes);
    }

    private Task PasteAsync() => PasteFromAsync(Clipboard.GetContent());

    private async Task PasteFromAsync(DataPackageView data)
    {
        var folder = _folder!;
        if (data.Contains(RemoteFormat) && _clipboard is { } items &&
            await MatchesSelectionAsync(data, items.Id))
        {
            if (!Current(folder) || _clipboard != items) return;
            if (items.Move) _clipboard = null;
            await ChangeAsync(async token =>
            {
                var report = BatchProgress(true, token);
                foreach (var entry in items.Entries)
                    await _files!.PasteAsync(entry, folder.Path, items.Move, report, token);
            }, transfer: true);
        }
        else if (data.Contains(StandardDataFormats.StorageItems))
        {
            var itemsFromPc = await data.GetStorageItemsAsync();
            if (Current(folder) && itemsFromPc.Count > 0 && itemsFromPc.All(x => !string.IsNullOrEmpty(x.Path)))
                await UploadAsync(itemsFromPc.Select(x => x.Path).ToArray());
        }
        else Message(UiText.Get("SftpNoPaste", "Copy items in this session or Explorer first."));
    }

    private Task ChangeAsync(Func<CancellationToken, Task> change, bool transfer = false) => RunAsync(async token =>
    {
        try { await Task.Run(() => change(token), token); }
        finally
        {
            if (!token.IsCancellationRequested && _files?.Connected == true)
                await ListAsync(_folder?.Path, false, token);
        }
        Message("");
    }, transfer);
}

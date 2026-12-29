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
    private enum SortBy { Name, Modified, Size }
    private SortBy _sort;
    private bool _descending;
    private const string RemoteFormat = "SerialMonitor.Sftp.Selection";
    private sealed record RemoteSelection(Guid Id, RemoteEntry[] Entries, bool Move);
    private RemoteSelection? _clipboard;

    private bool Current(RemoteFolder? folder) =>
        !_closed && !Busy && ShowingCurrentPath && ReferenceEquals(folder, _folder);

    private void ApplySort(bool preserve = false)
    {
        if (_folder is null || _closed) return;
        var sorted = _folder.Entries.Where(e => _showHidden || !e.Name.StartsWith('.')).OrderByDescending(e => e.Directory);
        var rows = (_sort switch
        {
            SortBy.Modified => _descending ? sorted.ThenByDescending(e => e.ModifiedUtc) : sorted.ThenBy(e => e.ModifiedUtc),
            SortBy.Size => _descending ? sorted.ThenByDescending(e => e.Length) : sorted.ThenBy(e => e.Length),
            _ => _descending ? sorted.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : sorted.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        }).ThenBy(e => e.Name, StringComparer.Ordinal).Select(e => new FileRow(e)).ToArray();
        ReplaceRows(rows, preserve);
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
        ApplySort();
    }

    private void Context(UIElement sender, ContextRequestedEventArgs e)
    {
        if (!Current(_folder) || _drag is not null) return;
        var pointer = e.TryGetPosition(_list, out var position);
        if (pointer)
        {
            var entry = sender == _list ? EntryAt(e.OriginalSource) : null;
            CreateMenu(entry).ShowAt(_list, position);
        }
        else
        {
            var selected = sender == _list ? _list.SelectedItem as FileRow : null;
            var menu = CreateMenu(selected?.Entry);
            if (selected is not null && _list.ContainerFromItem(selected) is FrameworkElement row) menu.ShowAt(row);
            else menu.ShowAt(_list, new Windows.Foundation.Point(0, 0));
        }
        e.Handled = true;
    }

    private MenuFlyout CreateMenu(RemoteEntry? entry)
    {
        var folder = _folder;
        var menu = new MenuFlyout();
        MenuFlyoutItem Add(IList<MenuFlyoutItemBase> items, string key, string text, Func<Task> action, string? shortcut = null)
        {
            var item = new MenuFlyoutItem
            {
                Name = key, Text = UiText.Get(key, text), KeyboardAcceleratorTextOverride = shortcut ?? ""
            };
            item.Click += async (_, _) => { if (Current(folder)) await FileActionAsync(action); };
            items.Add(item);
            return item;
        }

        void DirectoryActions(IList<MenuFlyoutItemBase> items)
        {
            Add(items, "SftpNewFolder", "New folder", NewFolderAsync);
            Add(items, "SftpUploadFiles", "Upload files", PickUploadFilesAsync);
            Add(items, "SftpUploadFolder", "Upload folder", PickUploadFolderAsync);
            Add(items, "SftpPaste", "Paste here", PasteAsync, "Ctrl+V");
        }

        var items = menu.Items;
        if (entry is not null)
        {
            var entries = Selection();
            if (entries.All(x => x.File || x.Directory))
            {
                if (entries.Length == 1 && entry.File)
                {
                    if (entry.Length >= RemoteTextFile.MaxBytes)
                        Add(items, "SftpView", "Open read-only", () => OpenItemAsync(entry), "Enter");
                    else
                    {
                        Add(items, "SftpEdit", "Edit text", () => OpenItemAsync(entry), "Enter");
                        Add(items, "SftpPlain", "Open as plain text", () => OpenTextAsync(entry, plain: true));
                        Add(items, "SftpOpenEncoding", "Open with encoding…", () => OpenEditorAsync(entry, false, true));
                    }
                }
                Add(items, "SftpDownload", "Download", () => PickDownloadAsync(entries));
                items.Add(new MenuFlyoutSeparator());
                Add(items, "SftpCut", "Cut", () => CopyAsync(entries, true), "Ctrl+X");
                Add(items, "SftpCopyItems", "Copy", () => CopyAsync(entries, false), "Ctrl+C");
            }
            Add(items, "SftpCopy", "Copy path", () =>
            {
                var data = new DataPackage();
                data.SetText(string.Join(Environment.NewLine, entries.Select(x => x.Path)));
                Clipboard.SetContent(data);
                return Task.CompletedTask;
            });
            items.Add(new MenuFlyoutSeparator());
            if (entries.Length == 1)
            {
                Add(items, "SftpRename", "Rename", () => EditNameAsync(entry), AppShortcuts.Catalog.Gestures(AppShortcutAction.SftpRename)[0]);
                if (entry.File || entry.Directory)
                    Add(items, "SftpPermissions", "Change permissions", () => EditPermissionsAsync(entry));
            }
            Add(items, "SftpDelete", "Delete", () => DeleteAsync(entries), "Del");
            items.Add(new MenuFlyoutSeparator());
            // Keep folder actions reachable even when the list has no empty space.
            var current = new MenuFlyoutSubItem { Name = "SftpCurrent", Text = UiText.Get("SftpCurrent", "Current folder") };
            AppToolTipService.SetToolTip(current, folder!.Path);
            DirectoryActions(current.Items);
            items.Add(current);
        }
        else
        {
            DirectoryActions(items);
            items.Add(new MenuFlyoutSeparator());
        }
        items.Add(SortMenu(folder));
        var hidden = new ToggleMenuFlyoutItem
        {
            Name = "SftpShowHidden", Text = UiText.Get("SftpShowHidden", "Show hidden files"), IsChecked = _showHidden
        };
        hidden.Click += (_, _) =>
        {
            if (!Current(folder) || _drag is not null) return;
            _showHidden = hidden.IsChecked;
            ApplySort();
        };
        items.Add(hidden);
        if (_history.Count > 0)
        {
            var previous = _history[^1];
            items.Add(new MenuFlyoutSeparator());
            var back = Add(items, "SftpBack", "Previous location", () => Navigate(previous, back: true),
                AppShortcuts.Catalog.Gestures(AppShortcutAction.SftpBack)[0]);
            AppToolTipService.SetToolTip(back, previous);
        }
        return menu;
    }

    private MenuFlyoutSubItem SortMenu(RemoteFolder? folder)
    {
        var sort = new MenuFlyoutSubItem { Name = "SftpSort", Text = UiText.Get("SftpSort", "Sort by") };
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
        return sort;
    }

    private async void FileKeys(object sender, KeyRoutedEventArgs e)
    {
        if (!Current(_folder)) return;
        var cut = AppShortcuts.Matches(AppShortcutAction.SftpCut, e.Key);
        var copy = AppShortcuts.Matches(AppShortcutAction.Copy, e.Key);
        var paste = AppShortcuts.Matches(AppShortcutAction.Paste, e.Key);
        var delete = AppShortcuts.Matches(AppShortcutAction.SftpDelete, e.Key);
        var open = AppShortcuts.Matches(AppShortcutAction.ListActivate, e.Key);
        var rename = AppShortcuts.Matches(AppShortcutAction.SftpRename, e.Key);
        if (!cut && !copy && !paste && !delete && !open && !rename) return;
        e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        var entries = Selection();
        if (rename)
        {
            if (entries.Length == 1) await FileActionAsync(() => EditNameAsync(entries[0]));
        }
        else if (open)
        {
            if (entries.Length == 1) await FileActionAsync(() => OpenItemAsync(entries[0]));
        }
        else if (paste) await FileActionAsync(PasteAsync);
        else if (entries.Length > 0)
            await FileActionAsync(() => delete ? DeleteAsync(entries) : CopyAsync(entries, cut));
    }

    private Task NewFolderAsync() => EditNameAsync(null);

    private async Task EditNameAsync(RemoteEntry? entry)
    {
        var folder = _folder!;
        var input = Input("RemoteName", entry?.Name ?? "");
        var label = entry is null ? UiText.Get("SftpNewFolder", "New folder") : UiText.Get("SftpRename", "Rename");
        input.Loaded += (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            if (entry is null) return;
            int dot = entry.Name.LastIndexOf('.');
            input.Select(0, entry.File && dot > 0 && dot < entry.Name.Length - 1 ? dot : entry.Name.Length);
        };
        var field = CompactForm.Row(UiText.Get("DialogName", "Name"), input, shortLabel: true);
        var dialog = Dialog(_tab, label, field, UiText.Get("SerialTabApply", "Apply"));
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
        _selectionInfo.Visibility = Visibility.Collapsed;
        _dragHint.Visibility = Visibility.Visible;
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
            await ChangeAsync(token => _files!.PasteAsync(items.Entries, folder.Path, items.Move,
                BatchProgress(true, token), token), transfer: true);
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
        finally { await RefreshAfterChangeAsync(token); }
        Message("");
    }, transfer);

    private async Task RefreshAfterChangeAsync(CancellationToken token)
    {
        var previous = _folder;
        try
        {
            if (!token.IsCancellationRequested && _files?.Connected == true)
                await ListAsync(previous?.Path, false, token);
        }
        finally
        {
            // The server may already have changed some entries when a batch
            // is cancelled or its refresh fails. Retain only the address.
            if (!_closed && ReferenceEquals(previous, _folder)) _list.ItemsSource = null;
        }
    }
}

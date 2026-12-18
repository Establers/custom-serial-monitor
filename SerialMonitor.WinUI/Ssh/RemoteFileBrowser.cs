using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

// All live controls and navigation state belong to the dispatcher. An operation
// holds this panel's single SFTP connection until it completes or is cancelled.
internal sealed partial class RemoteFileBrowser
{
    private readonly SerialTabWindow _host;
    private readonly SshTab _tab;
    private readonly DispatcherQueue _queue;
    private readonly SshSession _session;
    private readonly Button _back = Button("←");
    private readonly Button _up = Button("↑");
    private readonly Button _refresh = Button("↻");
    private readonly TextBox _path = Input("RemotePath", max: 4096);
    private readonly ListView _list = new()
    {
        Name = "RemoteFiles",
        SelectionMode = ListViewSelectionMode.Single,
        ItemContainerStyle = Style("CompactFileListItemStyle"),
        ItemTemplate = (DataTemplate)Application.Current.Resources["CompactFileListItemTemplate"]
    };
    private readonly Button _upload = TransferButton("SftpUpload", "Upload", "\uE74A");
    private readonly Button _download = TransferButton("SftpDownload", "Download", "\uE74B");
    private readonly Button _cancelBrowse = Button(UiText.Get("DialogCancel", "Cancel"), "SftpCancelBrowse");
    private readonly TextBlock _empty = new()
    {
        Text = UiText.Get("SftpEmpty", "Empty directory"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button _cancel = Button(UiText.Get("DialogCancel", "Cancel"), "SftpCancel");
    private readonly TextBlock _message = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _speed = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly List<string> _history = [];
    private RemoteFolder? _folder;
    private SftpService? _files;
    private CancellationTokenSource? _operation;
    private Task _work = Task.CompletedTask;
    private bool _closed;
    private int _fileVersion;
    private bool Busy => _operation is not null;
    private bool ShowingCurrentPath => _folder is not null && _path.Text == _folder.Path;
    internal bool Transferring { get; private set; }
    internal Border Panel { get; } = new() { Width = 334, Style = Style("CompactToolbarBorderStyle") };
    internal Border Footer { get; } = new() { Style = Style("CompactToolbarBorderStyle"), Visibility = Visibility.Collapsed };

    internal RemoteFileBrowser(SerialTabWindow host, SshTab tab, SshSession session)
    {
        (_host, _tab, _session, _queue) = (host, tab, session, tab.DispatcherQueue);
        var close = Button("×");
        AppToolTipService.SetToolTip(close, UiText.Get("SftpHide", "Hide files"));
        AppToolTipService.SetToolTip(_back, UiText.Get("SftpBack", "Back"));
        AppToolTipService.SetToolTip(_up, UiText.Get("SftpParent", "Parent directory"));
        AppToolTipService.SetToolTip(_refresh, UiText.Get("SftpRefresh", "Reload directory"));
        AutomationProperties.SetName(Panel, UiText.Get("SftpTitle", "Remote files"));
        var navigation = WithActions(_path, _refresh, close);
        var previous = new StackPanel { Orientation = Orientation.Horizontal, Children = { _back, _up } };
        var row = WithActions(previous, navigation);
        row.ColumnDefinitions[0].Width = GridLength.Auto;
        row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        var grid = new Grid { RowSpacing = 4, Padding = new Thickness(4) };
        void Add(FrameworkElement element, bool fill = false)
        {
            Grid.SetRow(element, grid.RowDefinitions.Count);
            grid.RowDefinitions.Add(new RowDefinition { Height = fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            grid.Children.Add(element);
        }
        Add(row);
        Add(_list, true);
        Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { _upload, _download, _cancelBrowse, _empty, _dragHint }
        });
        Panel.Child = grid;
        var progress = WithActions(_message, _progress, _speed, _cancel);
        progress.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        progress.ColumnSpacing = 12;
        Footer.Child = progress;
        close.Click += (_, _) => Toggle();
        _back.Click += (_, _) => { if (_history.Count > 0) _ = Navigate(_history[^1], back: true); };
        _up.Click += (_, _) => { if (_folder is not null) _ = Navigate(_folder.Path.TrimEnd('/') + "/.."); };
        _refresh.Click += (_, _) => _ = Navigate(_path.Text.Length > 0 ? _path.Text : _folder?.Path);
        _path.TextChanged += (_, _) => UpdateButtons();
        _path.KeyDown += (_, e) =>
        {
            if (!AppShortcuts.Matches(AppShortcutAction.EditorConfirm, e.Key)) return;
            e.Handled = true;
            _ = Navigate(_path.Text);
        };
        _list.SelectionChanged += (_, _) => UpdateButtons();
        _list.DoubleTapped += (_, e) =>
        {
            if (!Busy && EntryAt(e.OriginalSource) is { Directory: true } directory) _ = Navigate(directory.Path);
        };
        _list.RightTapped += Context;
        EnableDrag();
        _upload.Click += async (_, _) =>
        {
            try
            {
                var items = await OpenPicker(_host).PickMultipleFilesAsync();
                if (items is { Count: > 0 }) await UploadAsync(items.Select(item => item.Path).ToArray());
            }
            catch (Exception ex) { Message(ex.Message); }
        };
        _download.Click += async (_, _) =>
        {
            if (Selected is not { File: true } entry) return;
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_host));
                if (await picker.PickSingleFolderAsync() is { } folder) await DownloadAsync(entry, folder.Path);
            }
            catch (Exception ex) { Message(ex.Message); }
        };
        _cancelBrowse.Visibility = Visibility.Collapsed;
        _cancelBrowse.Click += (_, _) => _operation?.Cancel();
        _cancel.Click += (_, _) =>
        {
            if (Busy) _operation!.Cancel();
            else Footer.Visibility = Visibility.Collapsed;
        };
        UpdateButtons();
    }

    private static Button TransferButton(string name, string fallback, string glyph)
    {
        var button = Button("", name);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        var label = UiText.Get(name, fallback);
        AutomationProperties.SetName(button, label);
        AppToolTipService.SetToolTip(button, label);
        return button;
    }

    internal void Open() => _ = Navigate(null);

    internal void Toggle()
    {
        Panel.Visibility = Panel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (Panel.Visibility == Visibility.Visible && _folder is null) _ = Navigate(null);
    }

    private RemoteEntry? Selected => _list.SelectedIndex >= 0 && _folder is { } folder && _list.SelectedIndex < folder.Entries.Count
        ? folder.Entries[_list.SelectedIndex] : null;

    private RemoteEntry? EntryAt(object source)
    {
        for (var node = source as DependencyObject; node is not null && node != _list; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ListViewItem item) continue;
            _list.SelectedIndex = _list.IndexFromContainer(item);
            return Selected;
        }
        return null;
    }

    private void UpdateButtons()
    {
        _back.IsEnabled = !Busy && _history.Count > 0;
        _up.IsEnabled = !Busy && _folder is { Path: not "/" };
        _refresh.IsEnabled = _path.IsEnabled = !Busy;
        // A typed path is only a draft until navigation succeeds. Never act
        // on the previous directory while the address bar shows another one.
        _list.IsEnabled = ShowingCurrentPath;
        _upload.IsEnabled = !Busy && ShowingCurrentPath;
        _download.IsEnabled = !Busy && ShowingCurrentPath && Selected is { File: true };
        _empty.Visibility = !Busy && ShowingCurrentPath && _folder?.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _dragHint.Visibility = !Busy && ShowingCurrentPath && _folder?.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _cancel.Content = Busy ? UiText.Get("DialogCancel", "Cancel") : "×";
        _progress.Visibility = _speed.Visibility = Transferring ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Message(string message)
    {
        if (_closed) return;
        _message.Text = message;
        AppToolTipService.SetToolTip(_message, message);
        Footer.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Context(object sender, RightTappedRoutedEventArgs e)
    {
        if (Busy || EntryAt(e.OriginalSource) is not { } entry) return;
        e.Handled = true;
        var menu = new MenuFlyout();
        void Add(string label, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) =>
            {
                try { if (!_closed && !Busy) await action(); }
                catch (Exception ex) { Message(ex.Message); }
            };
            menu.Items.Add(item);
        }
        var rename = UiText.Get("SftpRename", "Rename");
        Add(rename, async () =>
        {
            var input = Input("RemoteName", entry.Name);
            var dialog = Dialog(_tab, rename, input, UiText.Get("SerialTabApply", "Apply"));
            if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary || input.Text == entry.Name) return;
            var name = input.Text;
            await RunAsync(async token =>
            {
                await Task.Run(() => _files!.RenameAsync(entry, name, token), token);
                await ListAsync(_folder?.Path, false, token);
            });
        });
        var delete = UiText.Get("SftpDelete", "Delete");
        Add(delete, async () =>
        {
            var dialog = Dialog(_tab, UiText.Get("SftpDeleteConfirm", "Delete this remote item?"), entry.Path, delete);
            if (await _tab.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            await RunAsync(async token =>
            {
                await Task.Run(() => _files!.DeleteAsync(entry, token), token);
                await ListAsync(_folder?.Path, false, token);
            });
        });
        Add(UiText.Get("SftpCopy", "Copy path"), () =>
        {
            var data = new DataPackage();
            data.SetText(entry.Path);
            Clipboard.SetContent(data);
            return Task.CompletedTask;
        });
        menu.ShowAt(_list, e.GetPosition(_list));
    }

    private Task Navigate(string? target, bool back = false) => RunAsync(token => ListAsync(target, back, token));

    private async Task ListAsync(string? target, bool back, CancellationToken token)
    {
        var displayedDirectory = _folder?.Path;
        var folder = await Task.Run(() => _files!.ListAsync(target, displayedDirectory, token), token);
        token.ThrowIfCancellationRequested();
        if (back) _history.RemoveAt(_history.Count - 1);
        else if (_folder is not null && folder.Path != _folder.Path)
        {
            _history.Add(_folder.Path);
            if (_history.Count > 64) _history.RemoveAt(0);
        }
        _folder = folder;
        _path.Text = folder.Path;
        _list.ItemsSource = folder.Entries.Select(entry => new FileRow(entry)).ToArray();
    }

    private sealed record FileRow(RemoteEntry Entry)
    {
        public string Name => Entry.Name;
        public string SizeText => Entry.File ? Size(Entry.Length) : "";
        public Style IconStyle => Style(IconKey());
        public override string ToString() => Name;

        private string IconKey()
        {
            if (Entry.Directory) return "FileListFolderIcon";
            if (!Entry.File) return "FileListLinkIcon";
            return Path.GetExtension(Name).ToLowerInvariant() switch
            {
                ".sh" or ".bash" or ".ps1" => "FileListScriptIcon",
                ".csv" or ".tsv" => "FileListTableIcon",
                ".md" => "FileListMarkdownIcon",
                ".conf" or ".cfg" or ".ini" or ".toml" or ".yaml" or ".yml" => "FileListSettingsIcon",
                ".json" or ".py" or ".js" or ".c" or ".h" or ".cpp" or ".cs" => "FileListCodeIcon",
                _ => "FileListDocumentIcon"
            };
        }
    }

    private Task RunAsync(Func<CancellationToken, Task> work, bool transfer = false)
    {
        if (_closed || Busy) return Task.CompletedTask;
        _operation = new CancellationTokenSource();
        Transferring = transfer;
        UpdateButtons();
        _progress.IsIndeterminate = transfer;
        _progress.Value = 0;
        _speed.Text = "";
        // The shared footer resizes the SSH terminal. Keep directory reads inside the panel.
        Message(transfer ? UiText.Get("SftpWorking", "Accessing remote files…") : "");
        return _work = ExecuteAsync(work, _operation.Token);
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        DispatcherQueueTimer? showCancel = null;
        try
        {
            if (!Transferring)
            {
                // Fast directory changes should not flash a cancel button.
                showCancel = _queue.CreateTimer();
                showCancel.IsRepeating = false;
                showCancel.Interval = TimeSpan.FromMilliseconds(400);
                showCancel.Tick += (_, _) =>
                {
                    if (!_closed && _operation?.Token == token) _cancelBrowse.Visibility = Visibility.Visible;
                };
                showCancel.Start();
            }
            if (_files?.Connected != true)
            {
                var previous = _files;
                _files = null;
                _files = await Task.Run(async () =>
                {
                    previous?.Dispose();
                    token.ThrowIfCancellationRequested();
                    return await _session.OpenFilesAsync(token);
                });
            }
            token.ThrowIfCancellationRequested();
            await work(token);
        }
        catch (OperationCanceledException) { Message(UiText.Get("SftpCancelled", "Cancelled")); }
        catch (Exception ex) { Message("SFTP · " + ex.Message); }
        finally
        {
            showCancel?.Stop();
            _cancelBrowse.Visibility = Visibility.Collapsed;
            _operation?.Dispose();
            _operation = null;
            Transferring = false;
            if (!_closed)
            {
                _progress.IsIndeterminate = false;
                _path.Text = _folder?.Path ?? "";
                UpdateButtons();
            }
        }
    }

    private Task<bool> ConfirmOverwriteAsync(string path, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
        {
            try
            {
                if (_closed || token.IsCancellationRequested) { answer.TrySetResult(false); return; }
                var dialog = Dialog(_tab, UiText.Get("SftpOverwritePrompt", "Replace the existing file?"),
                    path, UiText.Get("SftpOverwrite", "Replace"));
                answer.TrySetResult(await _tab.ShowDialogAsync(dialog) == ContentDialogResult.Primary);
            }
            catch (Exception ex) { answer.TrySetException(ex); }
        })) answer.TrySetResult(false);
        return answer.Task.WaitAsync(token);
    }

    private static string Size(double bytes) => bytes switch
    {
        >= 1048576 => $"{bytes / 1048576:N1} MiB",
        >= 1024 => $"{bytes / 1024:N1} KiB",
        _ => $"{bytes:N0} B"
    };

    private static string StageLabel(TransferStage stage, bool uploading) => stage switch
    {
        TransferStage.CheckingDestination => UiText.Get("SftpCheckingDestination", "Checking existing file…"),
        TransferStage.VerifyingRemote => UiText.Get("SftpVerifyingRemote", "Verifying remote file integrity…"),
        TransferStage.VerifyingLocal => UiText.Get("SftpVerifyingLocal", "Verifying local file integrity…"),
        TransferStage.Saving => UiText.Get("SftpSaving", "Saving file…"),
        TransferStage.Completed => uploading ? UiText.Get("SftpUploaded", "Upload complete") :
            UiText.Get("SftpDownloaded", "Download complete"),
        _ => uploading ? UiText.Get("SftpUploading", "Uploading…") : UiText.Get("SftpDownloading", "Downloading…")
    };

    private Action<TransferProgress> BeginFile(string name, bool uploading, CancellationToken token)
    {
        var label = (uploading ? "↑ " : "↓ ") + name;
        Message(label);
        _progress.IsIndeterminate = true;
        _progress.Value = 0;
        _speed.Text = "";
        var operation = _operation;
        var version = ++_fileVersion;
        TransferStage? lastStage = null;
        return p => _queue.TryEnqueue(() =>
        {
            // File names and stage labels can repeat in a batch. Never let a
            // delayed update overwrite the next file or the final result.
            if (_closed || token.IsCancellationRequested || operation != _operation || version != _fileVersion) return;
            if (lastStage != p.Stage)
            {
                lastStage = p.Stage;
                Message($"{StageLabel(p.Stage, uploading)}  {label}");
            }
            _progress.IsIndeterminate = p.Percent is null;
            _progress.Value = p.Percent ?? 0;
            _speed.Text = p.Percent is not { } percent ? "" : p.Stage == TransferStage.Completed ? "100%" :
                $"{percent}%   {Size(p.Bytes)} / {Size(p.Length)}   {Size(p.BytesPerSecond)}/s";
        });
    }

    private Task UploadAsync(IReadOnlyList<string> paths) => RunAsync(async token =>
    {
        var directory = _folder!.Path;
        var completed = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var report = BeginFile(Path.GetFileName(path), true, token);
            if (await Task.Run(() => _files!.UploadAsync(path, directory, p => ConfirmOverwriteAsync(p, token), report, token), token))
                completed++;
        }
        _fileVersion++;
        _progress.Visibility = _speed.Visibility = Visibility.Collapsed;
        Message(UiText.Get("SftpWorking", "Accessing remote files…"));
        await ListAsync(directory, false, token);
        var status = completed == paths.Count ? StageLabel(TransferStage.Completed, true) + " · 100%" :
            UiText.Get("SftpUpload", "Upload");
        Message($"{status} · {completed}/{paths.Count}");
    }, transfer: true);

    private Task DownloadAsync(RemoteEntry entry, string directory) => RunAsync(async token =>
    {
        var report = BeginFile(entry.Name, false, token);
        var saved = await Task.Run(() => _files!.DownloadAsync(entry, directory, p => ConfirmOverwriteAsync(p, token), report, token), token);
        Message(saved ? $"{StageLabel(TransferStage.Completed, false)} · 100% · {Path.Combine(directory, entry.Name)}" :
            UiText.Get("SftpCancelled", "Cancelled"));
    }, transfer: true);

    internal async Task StopAsync()
    {
        _closed = true;
        _drag?.Cancel();
        _operation?.Cancel();
        await _work;
        if (_files is not null) await Task.Run(_files.Dispose);
    }
}

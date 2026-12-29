using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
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
    private readonly Button _parent = IconButton("SftpParent", "Parent folder", "\uE72B");
    private readonly Button _refresh = IconButton("SftpRefresh", "Refresh", "\uE72C");
    private readonly TextBox _path = Input("RemotePath", max: 4096);
    private readonly ListView _list = new()
    {
        Name = "RemoteFiles",
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        SelectionMode = ListViewSelectionMode.Extended,
        IsMultiSelectCheckBoxEnabled = false,
        ItemContainerStyle = Style("CompactFileListItemStyle"),
        ItemTemplate = (DataTemplate)Application.Current.Resources["CompactFileListItemTemplate"]
    };
    private readonly Button _cancelBrowse = Button("Cancel", "SftpCancelBrowse");
    private readonly TextBlock _empty = new()
    {
        FontSize = 12, Opacity = .8,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    private readonly Button _cancel = Button("", "SftpCancel");
    private readonly FontIcon _dismissIcon = new() { Glyph = "\uE711", FontSize = 14 };
    private readonly TextBlock _message = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _speed = new()
    {
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly ColumnDefinition _counterColumn;
    private TransferProgress _counter;
    private readonly List<string> _history = [];
    private RemoteFolder? _folder;
    private SftpService? _files;
    private CancellationTokenSource? _operation;
    private Task _work = Task.CompletedTask;
    private bool _closed;
    private int _fileVersion;
    private bool Busy => _operation is not null;
    private bool ShowingCurrentPath => _tab.CanBrowseFiles && _folder is not null &&
        _path.Text == _folder.Path && _list.ItemsSource is not null;
    internal bool Transferring { get; private set; }
    internal SshPanelResize Resizer { get; }
    internal ResizeHandleControl ResizeHandle => Resizer.ResizeHandle;
    internal Border Panel { get; } = new() { Style = Style("CompactToolbarBorderStyle") };
    internal Border Footer { get; } = new() { Style = Style("CompactToolbarBorderStyle"), Visibility = Visibility.Collapsed };

    internal RemoteFileBrowser(SerialTabWindow host, SshTab tab, SshSession session)
    {
        (_host, _tab, _session, _queue) = (host, tab, session, tab.DispatcherQueue);
        var close = IconButton("SftpHide", "Hide files", "\uE711");
        var title = UiText.Get("SftpTitle", "Remote files");
        AutomationProperties.SetName(Panel, title);
        AutomationProperties.SetName(_list, title);
        AutomationProperties.SetName(_path, UiText.Get("SftpPath", "Remote path"));
        var navigation = WithActions(_parent, _path, _refresh, close);
        navigation.ColumnDefinitions[0].Width = GridLength.Auto;
        navigation.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        navigation.Margin = new Thickness(0, 0, 0, 6);
        var grid = new Grid { Padding = new Thickness(11, 9, 11, 5) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(navigation);

        _list.Margin = new Thickness(-6, 0, -6, 0);
        Grid.SetRow(_list, 1);
        Grid.SetRow(_empty, 1);
        grid.Children.Add(_list);
        grid.Children.Add(_empty);
        var summary = new Grid();
        summary.Children.Add(_selectionInfo);
        summary.Children.Add(_dragHint);
        var status = WithActions(summary, _cancelBrowse);
        status.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Grid.SetRow(status, 2);
        grid.Children.Add(status);
        Panel.Child = grid;
        Resizer = new(Panel, "SftpResize", UiText.Get("SftpResize", "Resize files. Double-click to reset."));
        _list.PreviewKeyDown += FileKeys;
        _message.FontSize = _speed.FontSize = _cancel.FontSize;
        var progress = WithActions(_message, _progress, _speed, _cancel);
        // Only the available width determines the position of the bar. Neither
        // the file name nor changing counters should move its endpoints.
        progress.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        _counterColumn = progress.ColumnDefinitions[2];
        _counterColumn.Width = new GridLength(.85, GridUnitType.Star);
        _counterColumn.MaxWidth = 268;
        progress.SizeChanged += (_, _) => ShowCounter(_counter);
        progress.ColumnSpacing = 12;
        Footer.Child = progress;
        close.Click += (_, _) => _tab.HideFiles();
        _parent.Click += (_, _) => _ = Navigate("..");
        _refresh.Click += (_, _) => _ = Navigate(_path.Text.Length > 0 ? _path.Text : _folder?.Path);
        _path.TextChanged += (_, _) => UpdateButtons();
        _path.KeyDown += (_, e) =>
        {
            if (!AppShortcuts.Matches(AppShortcutAction.EditorConfirm, e.Key)) return;
            e.Handled = true;
            if (!Busy && !e.KeyStatus.WasKeyDown) _ = Navigate(_path.Text);
        };
        _list.SelectionChanged += (_, _) =>
        {
            UpdateButtons();
            if (!_closed && !Busy && ShowingCurrentPath && _list.SelectedItems.Count == 1 &&
                _list.SelectedItem is FileRow { Entry.File: true })
                _host.PrepareEditorOnSelection(this);
        };
        _list.DoubleTapped += async (_, e) =>
        {
            if (Current(_folder) && EntryAt(e.OriginalSource) is { } entry)
                await FileActionAsync(() => OpenItemAsync(entry));
        };
        _parent.ContextRequested += Context;
        _list.ContextRequested += Context;
        status.ContextRequested += Context;
        EnableDrag();
        Panel.PreviewKeyDown += NavigationKeys;
        Panel.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(BackButton), true);
        LabelIcon(_cancelBrowse, UiText.Get("DialogCancel", "Cancel"));
        _cancelBrowse.Visibility = Visibility.Collapsed;
        _cancelBrowse.Click += (_, _) => _operation?.Cancel();
        _cancel.Click += (_, _) =>
        {
            if (Busy) _operation!.Cancel();
            else Footer.Visibility = Visibility.Collapsed;
        };
        UpdateButtons();
    }

    internal void Show()
    {
        if (_folder is null) _ = Navigate(null);
    }

    private RemoteEntry[] Selection() => _list.SelectedItems.Cast<FileRow>().Select(row => row.Entry).ToArray();

    private RemoteEntry? EntryAt(object source)
    {
        for (var node = source as DependencyObject; node is not null && node != _list; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ListViewItem item) continue;
            if (!item.IsSelected) _list.SelectedIndex = _list.IndexFromContainer(item);
            return (item.Content as FileRow)?.Entry;
        }
        return null;
    }

    private void UpdateButtons()
    {
        _refresh.IsEnabled = !Busy;
        // Disabling a focused path hands Enter to the next enabled button (Close).
        // Keep focus where the user put it, even across slow and cancelled reads.
        _path.IsReadOnly = Busy;
        // A typed path is only a draft until navigation succeeds. Never act
        // on the previous directory while the address bar shows another one.
        _list.IsEnabled = ShowingCurrentPath;
        var stale = _folder is not null && _list.ItemsSource is null;
        _parent.IsEnabled = !Busy && ShowingCurrentPath && _folder is { Path: not "/" };
        _empty.Visibility = !Busy && (stale || (ShowingCurrentPath && _list.Items.Count == 0))
            ? Visibility.Visible : Visibility.Collapsed;
        if (_empty.Visibility == Visibility.Visible)
            _empty.Text = stale ? UiText.Get("SftpRefreshNeeded", "Refresh to reload files.") : UiText.Get("SftpEmpty", "Empty directory");
        _dragHint.Visibility = !Busy && ShowingCurrentPath && _drag is not null
            ? Visibility.Visible : Visibility.Collapsed;
        ScheduleSelectionInfo();
        object action = Busy ? "Cancel" : _dismissIcon;
        if (!Equals(_cancel.Content, action))
        {
            _cancel.Content = action;
            LabelIcon(_cancel, Busy ? UiText.Get("DialogCancel", "Cancel") : UiText.Get("SshClose", "Close"));
        }
        _progress.Visibility = _speed.Visibility = Transferring ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(_message, Transferring ? 1 : 3);
    }

    private void Message(string message)
    {
        if (_closed) return;
        _message.Text = message;
        AppToolTipService.SetToolTip(_message, message);
        Footer.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task Navigate(string? target, bool back = false) => RunAsync(token => ListAsync(target, back, token));

    private async Task ListAsync(string? target, bool back, CancellationToken token, string? reveal = null)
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
        // Replacing a ListView source makes WinUI clear every selected row.
        // Keep the visual rows on a no-change refresh, but advance the folder
        // snapshot so outstanding context menus cannot act on an earlier read.
        var preserve = reveal is null && displayedDirectory == folder.Path;
        var unchanged = preserve && _list.ItemsSource is not null &&
            _folder is { } previous && previous.Entries.SequenceEqual(folder.Entries);
        _folder = folder;
        _path.Text = folder.Path;
        var label = UiText.Get("SftpParent", "Parent folder");
        var parent = ParentPath(folder.Path);
        LabelIcon(_parent, folder.Path == "/" ? label : $"{label} · {parent}");
        if (reveal is not null && Path.GetFileName(reveal).StartsWith('.')) _showHidden = true;
        if (!unchanged) ApplySort(preserve);
        if (reveal is not null && _list.ItemsSource is FileRow[] rows)
        {
            var index = Array.FindIndex(rows, row => row.Entry.Path == reveal);
            if (index < 0) Message(UiText.Get("SftpMissingFile", "File not found in this folder."));
            else
            {
                _list.SelectedIndex = index;
                _list.ScrollIntoView(rows[index]);
                if (_tab.CanFocusFiles) _list.Focus(FocusState.Programmatic);
            }
        }
    }

    private static string ParentPath(string path) => path[..Math.Max(1, path.LastIndexOf('/'))];

    private sealed record FileRow(RemoteEntry Entry)
    {
        // Keep the timestamp or extension visible when the name is clipped.
        private readonly int _split = SplitName(Entry.Name);
        public string Name => Entry.Name;
        public string NameStart => Name[.._split];
        public string NameEnd => Name[_split..];

        private static int SplitName(string name)
        {
            if (name.Length <= 16) return name.Length;
            var offsets = System.Globalization.StringInfo.ParseCombiningCharacters(name);
            return offsets.Length > 16 ? offsets[^10] : name.Length;
        }

        public string Modified => Entry.ModifiedUtc == default ? "" : Entry.ModifiedUtc.ToLocalTime().ToString("yy-MM-dd HH:mm");
        public string Details => Name + (Entry.File ? $"\n{SizeText}" : "") +
            (Entry.File && Entry.Length >= 1024 ? $"  ({Entry.Length:N0} B)" : "") +
            (Entry.ModifiedUtc == default ? "" : $"\n{Entry.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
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

    private Task RunAsync(Func<CancellationToken, Task> work, bool transfer = false) =>
        StartOperationAsync(work, transfer, null);

    private Task StartOperationAsync(Func<CancellationToken, Task> work, bool transfer, Action<Exception>? onError)
    {
        if (_closed || Busy || !_tab.CanBrowseFiles) return Task.CompletedTask;
        _operation = new CancellationTokenSource();
        Transferring = transfer;
        UpdateButtons();
        _progress.IsIndeterminate = transfer;
        _progress.Value = 0;
        ShowCounter(default);
        // The shared footer resizes the SSH terminal. Keep directory reads inside the panel.
        Message(transfer ? UiText.Get("SftpWorking", "Accessing remote files…") : "");
        return _work = ExecuteAsync(work, _operation.Token, onError);
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work, CancellationToken token, Action<Exception>? onError)
    {
        DispatcherQueueTimer? showCancel = null;
        try
        {
            _metadataCancel?.Cancel();
            // Do not start a second operation on a slow channel or keep a
            // foreground save waiting indefinitely for a background check.
            await _metadataRead.WaitAsync(TimeSpan.FromSeconds(5), token);
            token.ThrowIfCancellationRequested();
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
        catch (Exception ex) when (onError is not null) { onError(ex); }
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
        TransferStage.DownloadingBatch => UiText.Get("SftpDownloadingBatch", "Downloading and verifying…"),
        TransferStage.Saving => UiText.Get("SftpSaving", "Saving file…"),
        TransferStage.Completed => uploading ? UiText.Get("SftpUploaded", "Upload complete") :
            UiText.Get("SftpDownloaded", "Download complete"),
        _ => uploading ? UiText.Get("SftpUploading", "Uploading…") : UiText.Get("SftpDownloading", "Downloading…")
    };

    private Action<TransferProgress> BeginFile(string name, bool uploading, CancellationToken token)
    {
        var label = name.Length == 0 ? "" : (uploading ? "↑ " : "↓ ") + name;
        if (label.Length > 0) Message(label);
        _progress.IsIndeterminate = true;
        _progress.Value = 0;
        ShowCounter(default);
        var operation = _operation;
        var version = ++_fileVersion;
        TransferStage? lastStage = null;
        return p =>
        {
            if (_queue.HasThreadAccess) Render(p);
            else _queue.TryEnqueue(() => Render(p));
        };

        void Render(TransferProgress p)
        {
            // File names and stage labels can repeat in a batch. Never let a
            // delayed update overwrite the next file or the final result.
            if (_closed || token.IsCancellationRequested || operation != _operation || version != _fileVersion) return;
            if (lastStage != p.Stage)
            {
                lastStage = p.Stage;
                var stage = StageLabel(p.Stage, uploading);
                Message(label.Length == 0 ? stage : $"{stage}  {label}");
            }
            _progress.IsIndeterminate = p.Percent is null;
            _progress.Value = p.Percent ?? 0;
            ShowCounter(p);
        }
    }

    private void ShowCounter(TransferProgress progress)
    {
        _counter = progress;
        var value = progress.Percent is { } percent ? $"{percent}%" : "";
        var details = value;
        if (progress.Percent is >= 0 and < 100)
        {
            var batch = progress.Stage is TransferStage.DownloadingBatch or TransferStage.UploadingBatch;
            var amount = batch ? $"{progress.ProcessedItems:N0} / {progress.TotalItems:N0}" :
                $"{Size(progress.Bytes)} / {Size(progress.Length)}";
            details = $"{value}   {amount}   {Size(progress.BytesPerSecond)}/s";
            if (_counterColumn.ActualWidth >= 220) value = details;
            else if (batch && _counterColumn.ActualWidth >= 92) value += $"  {progress.ProcessedItems}/{progress.TotalItems}";
        }
        _speed.Text = value;
        AppToolTipService.SetToolTip(_speed, value == details ? null : details);
    }

    internal async Task StopAsync()
    {
        _closed = true;
        _host.DetachEditors(this);
        _drag?.Cancel();
        _operation?.Cancel();
        _metadataCancel?.Cancel();
        await _metadataRead;
        await _work;
        if (_files is not null) await Task.Run(_files.Dispose);
    }
}

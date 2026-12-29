using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab : UserControl, IConnectionTab
{
    private readonly SerialTabWindow _host;
    private readonly DialogGate _dialogs;
    private TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RemoteTextFile _file;
    private readonly bool _plainText;
    private CancellationTokenSource? _operation;
    private bool _active, _closed, _ready, _failed;
    private bool _unconfirmed, _tooLarge;
    private string _notice = "";
    internal RemoteFileBrowser? Owner { get; private set; }
    internal string RemotePath => _file.Entry.Path;
    internal bool Busy => _operation is not null;
    internal bool Dirty { get; private set; }
    internal string ModeGlyph => _file.IsReadOnly ? "\uE72E" : "\uE70F";
    private const int MaxMiB = RemoteTextFile.MaxBytes / (1024 * 1024);
    internal static string FormatError => UiText.Get("SftpEditorFormat", "Could not process the text.");

    internal static string TextError(RemoteTextError reason, string? encoding = null) => reason switch
    {
        RemoteTextError.UnsupportedEncoding => UiText.Get("SftpEditorEncoding",
            "Could not decode the file. Try Open with encoding…"),
        RemoteTextError.BomMismatch => UiText.Get("SftpEncodingMismatch", "The selected encoding conflicts with the file BOM."),
        RemoteTextError.PagedEncoding => UiText.Format("SftpEditorPagedEncoding",
            "Only UTF-8 files can be viewed in sections at {0} MiB or larger.", MaxMiB),
        RemoteTextError.Binary => UiText.Get("SftpEditorBinary",
            "Unsupported control characters. For UTF-16 without a BOM, choose the encoding manually."),
        RemoteTextError.SpecialPermissions => UiText.Get("SftpEditorSpecialPermissions",
            "Cannot edit files with setuid, setgid or sticky permissions."),
        RemoteTextError.Unrepresentable when encoding is not null => UiText.Format("SftpEditorUnrepresentable",
            "Could not save. Replace or remove characters that {0} cannot encode.", encoding),
        RemoteTextError.TooLarge => UiText.Format("SftpEditorTooLarge",
            "Keep editing. Reduce the file to under {0} MiB to save.", MaxMiB),
        _ => FormatError
    };

    public FrameworkElement Page => this;
    public string TabLabel { get; }
    public bool HasDialog => _dialogs.IsActive;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public IReadOnlyList<string> ActiveJobs() => Array.Empty<string>();
    public Task ShowTabSettingsAsync() => Task.CompletedTask;

    internal RemoteEditorTab(SerialTabWindow host, RemoteFileBrowser owner, RemoteTextFile file, string address, bool plainText, MonacoSurface surface)
    {
        (_host, Owner, _file) = (host, owner, file);
        _plainText = plainText;
        Surface = surface;
        _dialogs = new(ShowError);
        TabLabel = $"{address}  ·  {RemotePath}";
        InitializeComponent();
        CompareDevice.Content = CompareDeviceLabel;
        CompareDevice.Click += async (_, _) => await CompareDeviceAsync();
        RemoteFile.Text = TabLabel;
        AppToolTipService.SetToolTip(RemoteFile, TabLabel);
        SshUi.LabelIcon(SaveButton, UiText.Get("SftpEditorSave", "Save remote") + "  Ctrl+S");
        SshUi.LabelIcon(ReloadButton, UiText.Get("SftpEditorReload", "Reload from device"));
        SshUi.LabelIcon(PreviousPage, UiText.Get("SftpPreviousPage", "Previous section"));
        SshUi.LabelIcon(NextPage, UiText.Get("SftpNextPage", "Next section"));
        PreviousPage.Click += async (_, _) => await RunAsync(true, _file.PageIndex - 1);
        NextPage.Click += async (_, _) => await RunAsync(true, _file.PageIndex + 1);
        SaveButton.Click += async (_, _) => await ChangeAsync(false);
        SshUi.LabelIcon(CancelOperation, UiText.Get("DialogCancel", "Cancel"));
        CancelOperation.Click += (_, _) => _operation?.Cancel();
        ReloadButton.Click += async (_, _) => await ChangeAsync(true);
        PreviewKeyDown += (_, e) =>
        {
            if (!AppShortcuts.Matches(AppShortcutAction.GoTo, e.Key)) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) _ = GoToLineAsync();
        };
        Tools.PreviewKeyDown += async (_, e) =>
        {
            var save = AppShortcuts.Matches(AppShortcutAction.SftpSave, e.Key);
            if (!save && !AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key)) return;
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown) return;
            if (save) await ChangeAsync(false);
            else if (_ready && !Busy) Find();
        };
        void ArrangeTools(object sender, SizeChangedEventArgs args)
        {
            var wrap = Tools.ActualWidth < Actions.ActualWidth + 200;
            Grid.SetColumnSpan(TargetRow, wrap ? 2 : 1);
            Grid.SetRow(Actions, wrap ? 1 : 0);
            Grid.SetColumn(Actions, wrap ? 0 : 1);
            Grid.SetColumnSpan(Actions, wrap ? 2 : 1);
            Tools.RowSpacing = wrap ? 4 : 0;
        }
        Tools.SizeChanged += ArrangeTools;
        Actions.SizeChanged += ArrangeTools;
        ActualThemeChanged += (_, _) => Theme();
        Surface.Attach(this);
        Update();
    }

    private void Find()
    {
        Surface.Web.Focus(FocusState.Programmatic);
        Post(new { type = "find", id = DocumentId });
    }

    private void Update()
    {
        if (_closed) return;
        var online = Owner is not null && _ready && !Busy;
        UpdateWatch();
        CompareDevice.Visibility = _remoteChanged && online && !_file.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        ReloadButton.IsEnabled = online || (_loadTimedOut && !_failed && !Busy);
        FileIcon.Glyph = ModeGlyph;
        Pages.Visibility = _file.PageCount > 1 && !Busy ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = $"{_file.PageIndex + 1} / {_file.PageCount}";
        PreviousPage.IsEnabled = online && _file.PageIndex > 0;
        NextPage.IsEnabled = online && _file.PageIndex + 1 < _file.PageCount;
        SaveButton.IsEnabled = online && !_file.IsReadOnly && Dirty && !_tooLarge;
        CancelOperation.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = Busy || _file.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        StateLabel.Text = _failed || _loadTimedOut ? UiText.Get("SftpEditorError", "Editor error") :
            !_ready ? UiText.Get("SftpEditorLoading", "Loading…") :
            Owner is null ? UiText.Get("SshDisconnected", "Disconnected") :
            Busy ? UiText.Get("SftpEditorWorking", "Working…") :
            _unconfirmed || _remoteChanged ? UiText.Get("SftpEditorCheck", "Check device") :
            _file.IsReadOnly ? UiText.Get("SftpEditorReadOnly", "Read-only") :
            Dirty ? UiText.Get("SftpEditorDirty", "Unsaved changes") : UiText.Get("SftpEditorSaved", "Saved");
        RefreshHeader();
    }

    public void ReportError(string message)
    {
        _notice = message;
        ShowNotice(message);
    }

    private void ShowNotice(string message)
    {
        if (_closed) return;
        if (_loadTimedOut && !_failed)
            message = UiText.Get("SftpEditorNoResponse", "Editor not responding. Use Reload to check again without replacing edits.");
        if (message.Length == 0 && _remoteChanged && Owner is not null)
            message = UiText.Get("SftpEditorChanged", "Device file changed or was removed. Compare before saving.");
        if (message.Length == 0 && _watchFailed && Owner is not null)
            message = UiText.Get("SftpEditorWatchFailed", "Could not check the device file. Try Compare with device file.");
        if (_tooLarge)
        {
            var warning = TextError(RemoteTextError.TooLarge);
            message = message.Length == 0 ? warning : warning + "\n" + message;
        }
        Notice.Text = message;
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AppToolTipService.SetToolTip(Notice, message);
    }

    private void ShowInputWarning(string warning) =>
        ShowNotice(_notice.Length == 0 ? warning : warning + "\n" + _notice);

    private void ShowError(Exception ex) => ReportError(ex switch
    {
        RemoteTextException text => TextError(text.Reason, _file.EncodingName),
        IOException when _file.IsReadOnly => UiText.Get("SftpViewChanged", "Could not read this section. Reload the file from the device."),
        RemoteSaveUnconfirmedException => UiText.Get("SftpEditorUnconfirmed",
            "Could not confirm the save. Check the file contents and permissions on the device before retrying."),
        RemoteEditConflictException or FileNotFoundException => UiText.Get("SftpEditorConflict",
            "The remote file changed or was removed. Your edits are still here. Copy them before reloading."),
        InvalidDataException => FormatError,
        OperationCanceledException => UiText.Get("SftpCancelled", "Cancelled"),
        _ => "SFTP · " + ex.Message
    });

    internal void Detach()
    {
        Owner = null;
        Post(new { type = "offline", id = DocumentId });
        ReportError(UiText.Get("SftpEditorOffline", "Session ended. Copy any edits and reopen the file in a new connection."));
        Update();
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) =>
        _closed || !_active ? Task.FromResult(ContentDialogResult.None) :
            _dialogs.ShowAsync(() => dialog.ShowAsync().AsTask());

    internal async Task<bool> HasChangesAsync()
    {
        if (_file.IsReadOnly) return false;
        // Also query the page in case a final input message is still in flight.
        if (Dirty || !_hasModel) return Dirty;
        try { return await Surface.QueryAsync("dirty", DocumentId, 2) != "false"; }
        catch (Exception) { return true; }
    }

    private sealed record EditorSnapshot
    {
        public required string Text { get; init; }
        public required bool Crlf { get; init; }
    }

    private Task ChangeAsync(bool reload) => RunAsync(reload, null);

    private async Task ChooseEncodingAsync()
    {
        if (_closed || !_active || !_ready || Busy || HasDialog || _file.IsReadOnly || Owner is null) return;
        var file = _file;
        try
        {
            var choice = await SftpEncodingDialog.ChooseAsync(this, file.Entry, file, Dirty);
            if (choice is { } selected && _file == file && _active && !_closed)
                await RunAsync(!selected.Save, null, selected.Encoding);
        }
        catch (Exception ex) { if (!_closed) ShowError(ex); }
        finally { if (!_closed && _active && _ready) FocusDocument(); }
    }

    private async Task RunAsync(bool reload, long? page, RemoteTextEncoding? encoding = null)
    {
        if (reload && _loadTimedOut && !_failed && !Busy && _host.CanEdit(this))
        {
            ReloadButton.IsEnabled = false;
            await CheckLoadAsync();
            Update();
            return;
        }
        if (!_host.CanEdit(this) || Busy || !_ready || Owner is not { } owner ||
            (!reload && (_file.IsReadOnly || (!Dirty && encoding is null)))) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Update();
        var locked = !_file.IsReadOnly;
        try
        {
            // Reload needs only a locked dirty flag, never a copy of the draft.
            EditorSnapshot? snapshot = null;
            var discard = false;
            if (locked)
            {
                var query = reload ? "lockForReload" : encoding is null ? "snapshot" : "snapshotForEncoding";
                var raw = await Surface.QueryAsync(query, DocumentId, 5);
                operation.Token.ThrowIfCancellationRequested();
                if (reload) discard = JsonSerializer.Deserialize<bool>(raw);
                else if (raw == "false")
                {
                    if (encoding is not null && !_tooLarge) ShowInputWarning(TextError(RemoteTextError.TooLarge));
                    return;
                }
                else snapshot = await Task.Run(() =>
                    JsonSerializer.Deserialize<EditorSnapshot>(raw, JsonSerializerOptions.Web), operation.Token)
                    ?? throw new InvalidDataException();
            }
            if (discard)
            {
                var dialog = SshUi.Dialog(this, UiText.Get("SftpDiscardTitle", "Discard unsaved changes?"),
                    TabLabel, UiText.Get("SftpEditorReload", "Reload from device"));
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (Owner != owner || !_host.CanEdit(this)) return;
            var previous = _file;
            _file = await owner.EditAsync((files, token) => page switch
            {
                long index => files.ReadTextPageAsync(previous, index, token),
                null when reload => files.ReloadTextAsync(previous, token, encoding),
                _ => files.SaveTextAsync(previous, snapshot!.Text, token, snapshot.Crlf, encoding, recheck: _unconfirmed)
            }, !reload, operation.Token);
            if (_closed) return;
            if (reload)
            {
                BeginLoad();
                try { await LoadTextAsync(null, operation.Token); }
                catch
                {
                    // A cancelled copy hasn't replaced the locked browser model.
                    _file = previous;
                    _ready = !_failed;
                    throw;
                }
            }
            else FinishSave(true);
            locked = Dirty = _unconfirmed = _tooLarge = _remoteChanged = _watchFailed = false;
            if (Owner is not null && !_failed) ReportError("");
            if (reload) await WaitForModelAsync(operation.Token);
        }
        catch (RemoteTextException ex) when (ex.Reason is RemoteTextError.Unrepresentable or RemoteTextError.TooLarge)
        {
            ShowInputWarning(TextError(ex.Reason, encoding?.Name() ?? _file.EncodingName));
        }
        catch (RemoteSaveUnconfirmedException ex)
        {
            _unconfirmed = true;
            ShowError(ex);
        }
        catch (Exception ex) when (ex is RemoteEditConflictException or FileNotFoundException)
        {
            _remoteChanged = true;
            if (Owner is not null) ShowError(ex);
        }
        catch (Exception ex) { if (Owner is not null) ShowError(ex); }
        finally
        {
            if (locked) FinishSave(false);
            _operation = null;
            Update();
            PresentIfNeeded();
        }
    }

    private void FinishSave(bool saved) => Post(new
    {
        type = "finish", id = DocumentId, saved,
        encoding = saved ? new { codePage = _file.CodePage, bom = _file.Bom, format = _file.EncodingLabel } : null
    });

    private async Task LoadTextAsync(EditorTransfer? transfer, CancellationToken token = default)
    {
        CloseEditMenu();
        var surface = Surface;
        var load = _loadId;
        await surface.SendTextAsync(_file.Text, (text, draft) =>
            _closed || Surface != surface || load != _loadId ? null : new
        {
            type = "load", load, text, name = _file.Entry.Name, focus = _active,
            id = DocumentId, plainText = _plainText, show = surface.Current == this, online = Owner is not null,
            transfer = transfer is null ? null : new
            {
                viewState = transfer.ViewState, display = transfer.Display, crlf = transfer.Crlf, draft
            },
            format = _file.EncodingLabel,
            readOnly = _file.IsReadOnly, limit = RemoteTextFile.MaxBytes - 1,
            codePage = _file.CodePage, bom = _file.Bom, crlf = _file.NewLine == "\r\n",
            lang = System.Globalization.CultureInfo.CurrentUICulture.Name,
            labels = new
            {
                goToLine = JumpLabel,
                wordWrap = UiText.Get("SftpEditorWordWrap", "Word Wrap"),
                minimap = UiText.Get("SftpEditorMinimap", "Toggle Minimap"),
                whitespace = UiText.Get("SftpEditorWhitespace", "Toggle Render Whitespace"),
                encoding = UiText.Get("SftpFileEncoding", "File encoding"),
                eol = UiText.Get("SftpEditorSelectEol", "Select line endings for the entire file on save"),
                smaller = UiText.Get("SftpEditorSmaller", "Decrease editor font size (Ctrl+wheel down)"),
                larger = UiText.Get("SftpEditorLarger", "Increase editor font size (Ctrl+wheel up)"),
                resetSize = UiText.Get("SftpEditorResetSize", "Reset editor font size (13px)"),
                line = UiText.Get("SftpEditorLine", "Ln"), column = UiText.Get("SftpEditorColumn", "Col")
            }
        }, transfer?.Draft, token);
        if (_closed) return;
        if (transfer is null) _hasEdits = false;
        AppToolTipService.SetToolTip(StateLabel, _file.IsReadOnly
            ? UiText.Format("SftpReadOnlyHint", "Files of {0} MiB or more open read-only.", MaxMiB) : null);
    }

    internal void Receive(MonacoSurface sender, string? type, JsonElement data)
    {
        if (_closed || sender != Surface) return;
        switch (type)
        {
            case "loaded": ModelLoaded(data.GetProperty("load").GetInt64()); break;
            case "failed" when !_loaded.Task.IsCompleted && data.GetProperty("load").GetInt64() == _loadId:
                EditorFailed();
                break;
            case "contextMenuRequested": ShowEditMenu(data); break;
            case "dirty" when !_file.IsReadOnly:
                Dirty = data.GetProperty("value").GetBoolean();
                _hasEdits |= Dirty;
                if (!Dirty) ShowNotice(_notice);
                Update();
                break;
            case "limit" when !_file.IsReadOnly:
                _tooLarge = data.GetProperty("value").GetBoolean();
                ShowNotice(_notice);
                Update();
                break;
            case "pasteLimit" when !_file.IsReadOnly:
                ShowInputWarning(UiText.Get("SftpEditorPasteTooLarge", "Paste skipped. Paste smaller sections at a time."));
                break;
            case "save" when _active && _ready && Surface.Current == this && !_file.IsReadOnly: _ = ChangeAsync(false); break;
            case "compareRemote" when Surface.Current == this: _ = CompareDeviceAsync(); break;
            case "encoding" when Surface.Current == this: _ = ChooseEncodingAsync(); break;
            case "goToLine" when _active && _ready && Surface.Current == this: _ = GoToLineAsync(); break;
            case "shortcut" when _active && _ready && Surface.Current == this:
                _host.TerminalTabCommand(this, data.GetProperty("action").GetString() switch
                {
                    "NextTab" => "next", "PreviousTab" => "previous", "NewSerialTab" => "new",
                    "ReopenSerialTab" => "reopen", _ => null
                });
                break;
        }
    }

    internal void EditorFailed()
    {
        CloseEditMenu();
        _ready = false;
        _failed = true;
        _loaded.TrySetResult();
        Update();
        ReportError(UiText.Get("SftpEditorFailed", "Editor stopped. Close the tab and reopen the file."));
    }

    public Task ShutdownTabAsync()
    {
        _closed = true;
        UpdateWatch();
        CloseEditMenu();
        Owner = null;
        _loaded.TrySetResult();
        Surface.Release(this);
        return Task.CompletedTask;
    }
}

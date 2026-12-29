using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab : UserControl, IConnectionTab
{
    private const string Url = "https://editor.serialmonitor.local/sftp-editor.html";
    private readonly SerialTabWindow _host;
    private readonly DialogGate _dialogs;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RemoteTextFile _file;
    private readonly SftpSyntax _syntax;
    private PlainTextEditor? _plain;
    private WebView2? _web;
    private CoreWebView2? _core;
    private CancellationTokenSource? _operation;
    private bool _active, _closed, _ready, _navigated, _failed;
    private bool _unconfirmed;
    private string _notice = "";
    internal RemoteFileBrowser? Owner { get; private set; }
    internal string RemotePath => _file.Entry.Path;
    internal bool Busy => _operation is not null;
    internal bool Dirty { get; private set; }
    internal string ModeGlyph => _file.IsReadOnly ? "\uE72E" : "\uE70F";
    private const int MaxMiB = RemoteTextFile.MaxBytes / (1024 * 1024);
    internal static string FormatError => UiText.Get("SftpEditorFormat",
        "Open a UTF-8 text file with LF or CRLF and no special permission bits.");
    public FrameworkElement Page => this;
    public string TabLabel { get; }
    public bool HasDialog => _dialogs.IsActive;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public IReadOnlyList<string> ActiveJobs() => Array.Empty<string>();
    public Task ShowTabSettingsAsync() => Task.CompletedTask;

    internal RemoteEditorTab(SerialTabWindow host, RemoteFileBrowser owner, RemoteTextFile file, string address, SftpSyntax syntax)
    {
        (_host, Owner, _file) = (host, owner, file);
        _syntax = syntax;
        _dialogs = new(ShowError);
        TabLabel = $"{address}  ·  {RemotePath}";
        InitializeComponent();
        RemoteFile.Text = TabLabel;
        AppToolTipService.SetToolTip(RemoteFile, TabLabel);
        SaveLabel.Text = UiText.Get("SftpEditorSave", "Save remote");
        SshUi.LabelIcon(SaveButton, SaveLabel.Text + "  Ctrl+S");
        SshUi.LabelIcon(ReloadButton, UiText.Get("SftpEditorReload", "Reload from device"));
        SshUi.LabelIcon(PreviousPage, UiText.Get("SftpPreviousPage", "Previous section"));
        SshUi.LabelIcon(NextPage, UiText.Get("SftpNextPage", "Next section"));
        PreviousPage.Click += async (_, _) => await RunAsync(true, _file.PageIndex - 1);
        NextPage.Click += async (_, _) => await RunAsync(true, _file.PageIndex + 1);
        SaveButton.Click += async (_, _) => await ChangeAsync(false);
        CancelOperation.Content = UiText.Get("DialogCancel", "Cancel");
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
        Update();
    }

    private void Find()
    {
        if (_plain is not null) { _plain.Find(); return; }
        _web?.Focus(FocusState.Programmatic);
        Post(new { type = "find" });
    }

    private void Update()
    {
        if (_closed) return;
        var online = Owner is not null && _ready && !Busy;
        ReloadButton.IsEnabled = online;
        FileIcon.Glyph = ModeGlyph;
        Pages.Visibility = _file.PageCount > 1 && !Busy ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = $"{_file.PageIndex + 1} / {_file.PageCount}";
        PreviousPage.IsEnabled = online && _file.PageIndex > 0;
        NextPage.IsEnabled = online && _file.PageIndex + 1 < _file.PageCount;
        SaveButton.IsEnabled = online && !_file.IsReadOnly && Dirty;
        CancelOperation.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = Busy || _file.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
        StateLabel.Text = _failed ? UiText.Get("SftpEditorError", "Editor error") :
            !_ready ? UiText.Get("SftpEditorLoading", "Loading…") :
            Owner is null ? UiText.Get("SshDisconnected", "Disconnected") :
            Busy ? UiText.Get("SftpEditorWorking", "Working…") :
            _unconfirmed ? UiText.Get("SftpEditorCheck", "Check device") :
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
        Notice.Text = message;
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AppToolTipService.SetToolTip(Notice, message);
    }

    private void ShowLimit(bool limited)
    {
        var warning = UiText.Format("SftpEditorTooLarge",
            "Only this edit was skipped. Keep the file under {0} MiB.", MaxMiB);
        ShowNotice(limited ? (_notice.Length == 0 ? warning : warning + "\n" + _notice) : _notice);
    }

    private void ShowError(Exception ex) => ReportError(ex switch
    {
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
        if (Dirty || !_ready || _core is null) return Dirty;
        try { return await _core.ExecuteScriptAsync("remoteEditor.dirty()").AsTask().WaitAsync(TimeSpan.FromSeconds(2)) != "false"; }
        catch (Exception) { return true; }
    }

    private Task ChangeAsync(bool reload) => RunAsync(reload, null);

    private async Task RunAsync(bool reload, long? page)
    {
        if (!_host.CanEdit(this) || Busy || !_ready || Owner is not { } owner ||
            (!reload && (_file.IsReadOnly || !Dirty))) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Update();
        var locked = !_file.IsReadOnly;
        try
        {
            // Read-only pages never need a second copy of the displayed text.
            var text = _file.Text;
            if (_plain is not null) text = _plain.Snapshot();
            else if (locked)
            {
                var raw = await _core!.ExecuteScriptAsync("remoteEditor.snapshot()").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                operation.Token.ThrowIfCancellationRequested();
                text = JsonSerializer.Deserialize<string>(raw) ?? throw new InvalidDataException();
            }
            if (reload && text != _file.Text)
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
                null when reload => files.ReloadTextAsync(previous, token),
                _ => files.SaveTextAsync(previous, text, token)
            }, !reload, operation.Token);
            if (_closed) return;
            if (reload && _plain is not null) await InitializeAsync();
            else if (reload) LoadText();
            else FinishSave(true);
            locked = Dirty = _unconfirmed = false;
            if (Owner is not null && !_failed) ReportError("");
        }
        catch (RemoteSaveUnconfirmedException ex)
        {
            _unconfirmed = true;
            ShowError(ex);
        }
        catch (Exception ex) { if (Owner is not null) ShowError(ex); }
        finally
        {
            if (locked) FinishSave(false);
            _operation = null;
            Update();
        }
    }

    private void FinishSave(bool saved)
    {
        if (_plain is not null) _plain.Finish(saved);
        else Post(new { type = "finish", saved });
    }

    public void SetTabState(bool visible, bool active)
    {
        var focus = !_active && active;
        _active = active;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (focus && _ready)
        {
            if (_plain is not null) { _plain.FocusDocument(); return; }
            _web?.Focus(FocusState.Programmatic);
            Post(new { type = "focus" });
        }
    }

    private void ReleasePlainText()
    {
        if (_plain is null) return;
        EditorSlot.Children.Remove(_plain);
        _plain.Release();
        _plain = null;
    }

    internal async Task InitializeAsync()
    {
        try
        {
            _ready = false;
            if (UsePlainText())
            {
                if (_plain is null)
                {
                    _plain = new PlainTextEditor();
                    _plain.Changed += dirty => { if (Dirty != dirty) { Dirty = dirty; Update(); } };
                    _plain.Limit += ShowLimit;
                    _plain.Error += ReportError;
                    _plain.Save += async () => await ChangeAsync(false);
                    _plain.Jump += () => _ = GoToLineAsync();
                }
                if (_plain.TryLoadFile(_file, FileFormat()))
                {
                    if (_plain.Parent is null)
                    {
                        // Let the tab and file browser finish opening before first layout.
                        await Task.Yield();
                        if (_closed) return;
                        EditorSlot.Children.Add(_plain);
                    }
                    _ready = true;
                    Update();
                    if (_active) _plain.FocusDocument();
                    return;
                }
            }
            ReleasePlainText();
            var environment = await _host.WebEnvironment;
            if (_closed) return;
            _web = new WebView2 { Name = "Editor" };
            EditorSlot.Children.Add(_web);
            await _web.EnsureCoreWebView2Async(environment);
            if (_closed) return;
            var core = _core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping("editor.serialmonitor.local",
                Path.Combine(AppContext.BaseDirectory, "Assets", "xterm"), CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += static (_, e) => e.Handled = true;
            core.PermissionRequested += static (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.ProcessFailed += Failed;
            core.WebMessageReceived += Message;
            _web.Source = new Uri(Url);
            await _loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _failed = true;
            Update();
            ShowError(ex);
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        args.Cancel = _closed || _navigated || args.Uri != Url;
        if (!args.Cancel) _navigated = true;
    }

    private void Post(object message)
    {
        if (_closed || _core is null) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void Theme() => Post(new { type = "theme", light = ActualTheme == ElementTheme.Light });

    // An open tab keeps its language across reloads and read-only page changes.
    private bool UsePlainText() => _syntax == SftpSyntax.Plain && !_file.IsReadOnly &&
        PlainTextEditor.CanLayout(_file.Text);

    private string FileFormat()
    {
        var encoding = _file.Bom ? "UTF-8 BOM" : "UTF-8";
        var eol = _file.NewLine == "\r\n" ? "CRLF" : "LF";
        return $"{_syntax.Label}   ·   {encoding}   ·   {eol}";
    }

    private void LoadText()
    {
        var paged = _file.PageCount > 1;
        AppToolTipService.SetToolTip(StateLabel, _file.IsReadOnly
            ? UiText.Format("SftpReadOnlyHint", "Files of {0} MiB or more open read-only.", MaxMiB) : null);
        Post(new
        {
            type = "load", text = _file.Text, name = _file.Entry.Name, kind = _syntax.Kind, focus = _active,
            format = FileFormat(),
            readOnly = _file.IsReadOnly, limit = RemoteTextFile.MaxBytes - 1,
            bytes = _file.Entry.Length,
            bom = _file.Bom, crlf = _file.NewLine == "\r\n",
            lang = System.Globalization.CultureInfo.CurrentUICulture.Name,
            labels = new
            {
                find = paged ? UiText.Get("SftpFindPage", "Find in this section") : UiText.Get("SftpEditorFind", "Find in file"),
                previous = UiText.Get("SshPreviousMatch", "Previous"),
                next = UiText.Get("SshNextMatch", "Next"), close = UiText.Get("DialogCancel", "Cancel"),
                goToLine = JumpLabel,
                skipped = UiText.Get("SftpEditorHighlightSkipped", "Highlighting skipped"),
                line = UiText.Get("SftpEditorLine", "Ln"), column = UiText.Get("SftpEditorColumn", "Col")
            }
        });
    }

    private void Message(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || args.Source != Url) return;
        try
        {
            using var json = JsonDocument.Parse(args.WebMessageAsJson);
            var data = json.RootElement;
            switch (data.GetProperty("type").GetString())
            {
                case "ready" when !_ready: Theme(); LoadText(); break;
                case "loaded": _ready = true; _failed = false; _loaded.TrySetResult(); Update(); break;
                case "dirty" when !_file.IsReadOnly: Dirty = data.GetProperty("value").GetBoolean(); Update(); break;
                case "limit" when !_file.IsReadOnly:
                    // A rejected edit must not erase a conflict or disconnect notice.
                    ShowLimit(data.GetProperty("value").GetBoolean());
                    break;
                case "save" when _active && !_file.IsReadOnly: _ = ChangeAsync(false); break;
                case "goToLine" when _active: _ = GoToLineAsync(); break;
                case "shortcut" when _active:
                    _host.TerminalTabCommand(this, data.GetProperty("action").GetString() switch
                    {
                        "NextTab" => "next", "PreviousTab" => "previous", "NewSerialTab" => "new",
                        "ReopenSerialTab" => "reopen", _ => null
                    });
                    break;
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void Failed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        _ready = false;
        _failed = true;
        _loaded.TrySetResult();
        Update();
        ReportError(UiText.Get("SftpEditorFailed", "Editor stopped. Close the tab and reopen the file."));
    }

    public Task ShutdownTabAsync()
    {
        _closed = true;
        Owner = null;
        _loaded.TrySetResult();
        // Close alone leaves the editor and its document reachable through
        // CoreWebView2 event handlers. Break the cycle even if teardown fails.
        var core = _core;
        var web = _web;
        _core = null;
        _web = null;
        try
        {
            if (core is not null)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.ProcessFailed -= Failed;
                core.WebMessageReceived -= Message;
            }
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        if (web is not null)
        {
            try { web.Close(); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
            EditorSlot.Children.Remove(web);
        }
        ReleasePlainText();
        return Task.CompletedTask;
    }
}

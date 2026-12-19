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
    private CoreWebView2? _core;
    private CancellationTokenSource? _operation;
    private bool _active, _closed, _ready, _navigated, _failed;
    private bool _unconfirmed;
    private string _notice = "";
    internal RemoteFileBrowser? Owner { get; private set; }
    internal string RemotePath => _file.Entry.Path;
    internal bool Busy => _operation is not null;
    internal bool Dirty { get; private set; }
    private const int MaxMiB = RemoteTextFile.MaxBytes / (1024 * 1024);
    internal static string FormatError => UiText.Format("SftpEditorFormat",
        "Open a UTF-8 text file up to {0} MiB with LF or CRLF.", MaxMiB);
    public FrameworkElement Page => this;
    public string TabLabel { get; }
    public bool HasDialog => _dialogs.IsActive;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public IReadOnlyList<string> ActiveJobs() => Array.Empty<string>();
    public Task ShowTabSettingsAsync() => Task.CompletedTask;

    internal RemoteEditorTab(SerialTabWindow host, RemoteFileBrowser owner, RemoteTextFile file, string address)
    {
        (_host, Owner, _file) = (host, owner, file);
        _dialogs = new(ShowError);
        TabLabel = $"{address}  ·  {RemotePath}";
        InitializeComponent();
        RemoteFile.Text = TabLabel;
        AppToolTipService.SetToolTip(RemoteFile, TabLabel);
        SaveLabel.Text = UiText.Get("SftpEditorSave", "Save remote");
        SshUi.LabelIcon(SaveButton, SaveLabel.Text + "  Ctrl+S");
        SshUi.LabelIcon(ReloadButton, UiText.Get("SftpEditorReload", "Reload from device"));
        SaveButton.Click += async (_, _) => await ChangeAsync(false);
        CancelOperation.Content = UiText.Get("DialogCancel", "Cancel");
        CancelOperation.Click += (_, _) => _operation?.Cancel();
        ReloadButton.Click += async (_, _) => await ChangeAsync(true);
        Tools.PreviewKeyDown += async (_, e) =>
        {
            var save = AppShortcuts.Matches(AppShortcutAction.SftpSave, e.Key);
            if (!save && !AppShortcuts.Matches(AppShortcutAction.SearchFocus, e.Key)) return;
            e.Handled = true;
            if (e.KeyStatus.WasKeyDown) return;
            if (save) await ChangeAsync(false);
            else if (_ready && !Busy) Find();
        };
        Tools.SizeChanged += (_, _) =>
        {
            var wrap = Tools.ActualWidth < Actions.ActualWidth + 200;
            Grid.SetColumnSpan(TargetRow, wrap ? 2 : 1);
            Grid.SetRow(Actions, wrap ? 1 : 0);
            Grid.SetColumn(Actions, wrap ? 0 : 1);
            Grid.SetColumnSpan(Actions, wrap ? 2 : 1);
            Tools.RowSpacing = wrap ? 4 : 0;
        };
        ActualThemeChanged += (_, _) => Theme();
        Update();
    }

    private void Find()
    {
        Editor.Focus(FocusState.Programmatic);
        Post(new { type = "find" });
    }

    private void Update()
    {
        if (_closed) return;
        var online = Owner is not null && _ready && !Busy;
        ReloadButton.IsEnabled = online;
        SaveButton.IsEnabled = online && Dirty;
        CancelOperation.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = Busy ? Visibility.Collapsed : Visibility.Visible;
        StateLabel.Text = _failed ? UiText.Get("SftpEditorError", "Editor error") :
            !_ready ? UiText.Get("SftpEditorLoading", "Loading…") :
            Owner is null ? UiText.Get("SshDisconnected", "Disconnected") :
            Busy ? UiText.Get("SftpEditorWorking", "Working…") :
            _unconfirmed ? UiText.Get("SftpEditorCheck", "Check device") :
            Dirty ? UiText.Get("SftpEditorDirty", "Modified") : UiText.Get("SftpEditorSaved", "Saved");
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

    private void ShowError(Exception ex) => ReportError(ex switch
    {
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
        // Also query the page in case a final input message is still in flight.
        if (Dirty || !_ready || _core is null) return Dirty;
        try { return await _core.ExecuteScriptAsync("remoteEditor.dirty()").AsTask().WaitAsync(TimeSpan.FromSeconds(2)) != "false"; }
        catch (Exception) { return true; }
    }

    private async Task ChangeAsync(bool reload)
    {
        if (!_host.CanEdit(this) || Busy || !_ready || Owner is not { } owner || (!reload && !Dirty)) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        Update();
        var locked = true;
        try
        {
            var raw = await _core!.ExecuteScriptAsync("remoteEditor.snapshot()").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            operation.Token.ThrowIfCancellationRequested();
            var text = JsonSerializer.Deserialize<string>(raw) ?? throw new InvalidDataException();
            if (reload && text != _file.Text)
            {
                var dialog = SshUi.Dialog(this, UiText.Get("SftpDiscardTitle", "Discard unsaved changes?"),
                    TabLabel, UiText.Get("SftpEditorReload", "Reload from device"));
                if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (Owner != owner || !_host.CanEdit(this)) return;
            var previous = _file;
            _file = await owner.EditAsync((files, token) => reload
                ? files.ReloadTextAsync(previous, token)
                : files.SaveTextAsync(previous, text, token), !reload, operation.Token);
            if (_closed) return;
            if (reload) LoadText();
            else Post(new { type = "finish", saved = true });
            locked = Dirty = _unconfirmed = false;
            if (Owner is not null) ReportError("");
        }
        catch (RemoteSaveUnconfirmedException ex)
        {
            _unconfirmed = true;
            ShowError(ex);
        }
        catch (Exception ex) { if (Owner is not null) ShowError(ex); }
        finally
        {
            if (locked) Post(new { type = "finish", saved = false });
            _operation = null;
            Update();
        }
    }

    public void SetTabState(bool visible, bool active)
    {
        var focus = !_active && active;
        _active = active;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (focus && _ready)
        {
            Editor.Focus(FocusState.Programmatic);
            Post(new { type = "focus" });
        }
    }

    internal async Task InitializeAsync()
    {
        try
        {
            var environment = await _host.WebEnvironment;
            if (_closed) return;
            await Editor.EnsureCoreWebView2Async(environment);
            if (_closed) return;
            var core = _core = Editor.CoreWebView2;
            core.Settings.AreDevToolsEnabled = core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping("editor.serialmonitor.local",
                Path.Combine(AppContext.BaseDirectory, "Assets", "xterm"), CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, e) =>
            {
                e.Cancel = _closed || _navigated || e.Uri != Url;
                if (!e.Cancel) _navigated = true;
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.ProcessFailed += Failed;
            core.WebMessageReceived += Message;
            Editor.Source = new Uri(Url);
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

    private void Post(object message)
    {
        if (_closed || _core is null) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void Theme() => Post(new { type = "theme", light = ActualTheme == ElementTheme.Light });

    private void LoadText()
    {
        var kind = Path.GetExtension(_file.Entry.Name).ToLowerInvariant() switch
        {
            ".json" => "json", ".cfg" or ".ini" or ".conf" or ".properties" => "ini",
            ".sh" or ".bash" => "sh", ".log" => "log", _ => "txt"
        };
        var encoding = _file.Bom ? "UTF-8 BOM" : "UTF-8";
        var eol = _file.NewLine == "\r\n" ? "CRLF" : "LF";
        Post(new
        {
            type = "load", text = _file.Text, name = _file.Entry.Name, kind, focus = _active,
            format = $"{kind.ToUpperInvariant()}   ·   {encoding}   ·   {eol}", limit = RemoteTextFile.MaxBytes,
            bom = _file.Bom, crlf = _file.NewLine == "\r\n",
            lang = System.Globalization.CultureInfo.CurrentUICulture.Name,
            labels = new
            {
                find = UiText.Get("SftpEditorFind", "Find in file"), previous = UiText.Get("SshPreviousMatch", "Previous"),
                next = UiText.Get("SshNextMatch", "Next"), close = UiText.Get("DialogCancel", "Cancel"),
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
                case "dirty": Dirty = data.GetProperty("value").GetBoolean(); Update(); break;
                case "limit":
                    // A rejected edit must not erase a conflict or disconnect notice.
                    var warning = UiText.Format("SftpEditorTooLarge",
                        "This edit would exceed {0} MiB. Shorten the text and try again.", MaxMiB);
                    ShowNotice(data.GetProperty("value").GetBoolean()
                        ? (_notice.Length == 0 ? warning : warning + "\n" + _notice) : _notice);
                    break;
                case "save" when _active: _ = ChangeAsync(false); break;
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
        try
        {
            if (_core is not null)
            {
                _core.ProcessFailed -= Failed;
                _core.WebMessageReceived -= Message;
            }
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        Editor.Close();
        return Task.CompletedTask;
    }
}

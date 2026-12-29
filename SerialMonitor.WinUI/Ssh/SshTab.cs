using System.Diagnostics.CodeAnalysis;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SshTab : UserControl, IConnectionTab
{
    private readonly SerialTabWindow _host;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _queue;
    private readonly SshProfileStore _store;
    private readonly DialogGate _dialogs;
    private readonly TextBlock _address = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _status = new()
    {
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320
    };
    private readonly TextBlock _hint = new()
    {
        Text = UiText.Get("SshReady", "Select Connect to open the SSH console."),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75
    };
    private readonly SshToolbar _toolbar;
    private readonly Button _connect = SshUi.Button("", "SshConnect");
    private readonly Button _disconnect = SshUi.Button("", "SshDisconnect");
    private SshTerminal _terminal;
    private readonly Button _files = SshUi.Button("", "SftpFiles");
    private RemoteFileBrowser? _browser;
    private readonly Grid _layout = new() { Padding = new Thickness(4), RowSpacing = 4 };
    private readonly Grid _body = new();
    private CancellationTokenSource? _connection;
    private CancellationTokenSource? _retry;
    private Task _running = Task.CompletedTask;
    private SshSession? _session;
    private bool _closed, _attempted, _changingProfile;
    private string? _failure;

    public FrameworkElement Page => this;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public string TabLabel => $"SSH · {(Profile.Name.Length == 0 ? Profile.DisplayAddress() : Profile.Name)}";
    public bool HasDialog => _dialogs.IsActive;
    internal SshProfile Profile { get; private set; }
    private bool CanConfigure => !_changingProfile && (_connection is null ||
        (_session is not null && !_connection.IsCancellationRequested));
    internal string Indicator => _failure is not null ? "SerialTabFaultStyle" : _session is not null ?
        "SerialTabConnectedStyle" : _connection is not null ? "SerialTabWaitingStyle" : "SerialTabIdleStyle";
    internal string Status => _status.Text;
    private string ConnectLabel => _attempted ? UiText.Get("SshReconnect", "Reconnect") : UiText.Get("ActionConnect", "Connect");

    internal SshTab(SerialTabWindow host, SshProfileStore store, SshProfile profile)
    {
        (_host, _store, Profile) = (host, store, profile);
        _queue = host.DispatcherQueue;
        _dialogs = new(ex => ReportError(ex.Message));
        _terminal = CreateTerminal();
        _find.Click += (_, _) => { try { _terminal.Find(); } catch (Exception ex) { ReportError(ex.Message); } };
        _connect.Click += async (_, _) => await ShowConnectionAsync();
        _disconnect.Click += (_, _) => _connection?.Cancel();
        _log.Click += async (_, _) => await ToggleLogAsync();
        _logFolder.Click += async (_, _) => await OpenLogFolderAsync();
        _files.Click += (_, _) => ToggleFiles();
        _agent.Click += async (_, _) => await ShowAgentAsync();
        _commands.Click += async (_, _) => await ToggleCommandsAsync();
        _address.FontSize = _status.FontSize = _connect.FontSize;
        _toolbar = new SshToolbar(_address, _status, _find, _connect, _commands, _files, _agent, _log, _logFolder, _disconnect);
        SelectPanel(null);
        var layout = _layout;
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var bar = new Border { Style = SshUi.Style("CompactToolbarBorderStyle"), Child = _toolbar };
        layout.Children.Add(bar);
        Grid.SetRow(_body, 1);
        _body.ColumnDefinitions.Add(new ColumnDefinition());
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _body.RowDefinitions.Add(new RowDefinition());
        _body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _body.SizeChanged += (_, _) => ArrangePanels();
        _terminal.View.Visibility = Visibility.Collapsed;
        _body.Children.Add(_terminal.View);
        _body.Children.Add(_hint);
        layout.Children.Add(_body);
        Content = layout;
        // GotFocus can arrive after a rapid switch away and back. Record the
        // target synchronously without changing focus during the event.
        GettingFocus += (_, args) => _commandPanel?.RememberFocus(args.NewFocusedElement as Control);
        ActualThemeChanged += (_, _) => ApplyAppearance();
        Update();
    }

    private SshTerminal CreateTerminal() => new(_host, action => _host.TerminalTabCommand(this, action switch
    {
        "NextTab" => "next", "PreviousTab" => "previous", "NewSerialTab" => "new",
        "ReopenSerialTab" => "reopen", _ => null
    }), Paste, ReportError, Fail);

    private async Task InitializeTerminalAsync()
    {
        await _host.EnsureSshSettingsAsync();
        if (_closed) throw new OperationCanceledException();
        if (!_terminal.CanReuse)
        {
            var previous = _terminal;
            var replacement = CreateTerminal();
            replacement.Active = previous.Active;
            _body.Children.Remove(previous.View);
            _body.Children.Add(replacement.View);
            _terminal = replacement;
            previous.Close();
        }
        _terminal.View.Visibility = Visibility.Visible;
        await _terminal.InitializeAsync();
        _find.IsEnabled = true;
    }

    // Cancellation precedes toolbar updates and teardown of the separate SFTP client.
    [MemberNotNullWhen(true, nameof(_session))]
    internal bool CanBrowseFiles => !_closed && _session is not null && _connection is { IsCancellationRequested: false };
    internal bool CanFocusFiles => CanBrowseFiles && _terminal.Active && !HasDialog && _browser?.Panel.Visibility == Visibility.Visible;

    // The two panels share a slot. Keep the resize handles and the toolbar
    // selection in sync even when navigating here from a remote editor.
    private void SelectPanel(SshPanelResize? panel)
    {
        var commands = panel is not null && panel == _commandPanel?.Resizer;
        var files = panel is not null && panel == _browser?.Resizer;
        _commandPanel?.Resizer.SetVisible(commands);
        _browser?.Resizer.SetVisible(files);
        SshTool.Set(_commands, SshTool.Commands, commands ? UiText.Get("SshCommandHide", "Hide quick commands") :
            UiText.Get("SshCommands", "Quick commands"), active: commands);
        SshTool.Set(_files, SshTool.Folder, files ? UiText.Get("SftpHide", "Hide files") :
            UiText.Get("SftpTitle", "Remote files"), active: files);
    }

    internal bool ShowEditorFolder(RemoteFileBrowser browser)
    {
        if (_browser != browser || !CanBrowseFiles || !_terminal.Active) return false;
        SelectPanel(browser.Resizer);
        return true;
    }

    internal void HideFiles()
    {
        if (_browser?.Panel.Visibility != Visibility.Visible) return;
        SelectPanel(null);
        _terminal.FocusConsole();
    }

    private void ToggleFiles()
    {
        if (!CanBrowseFiles) return;
        if (_browser?.Panel.Visibility == Visibility.Visible)
        {
            HideFiles();
            return;
        }
        if (_browser is null)
        {
            _browser = new(_host, this, _session);
            Grid.SetRow(_browser.Footer, 2);
            _body.Children.Add(_browser.Panel);
            _body.Children.Add(_browser.ResizeHandle);
            ArrangePanels();
            _layout.Children.Add(_browser.Footer);
        }
        SelectPanel(_browser.Resizer);
        _browser.Show();
    }

    // Reposition the live panels in place. An Auto row/column releases its
    // space as soon as both panels collapse, including via their close buttons.
    private void ArrangePanels()
    {
        if (_body.ActualWidth <= 0 || _body.ActualHeight <= 0) return;
        if (_browser is { } browser) Place(browser.Panel, 368, browser.Resizer);
        if (_commandPanel is not null) Place(_commandPanel, 334, _commandPanel.Resizer);

        void Place(FrameworkElement panel, double sideWidth, SshPanelResize resizer)
        {
            const double minimumConsoleWidth = 200;
            const double gap = SshPanelResize.HandleSize;
            // Use the default width for docking so dragging cannot switch axes.
            var maxWidth = _body.ActualWidth - gap - minimumConsoleWidth;
            var below = maxWidth < sideWidth;
            var maxHeight = _body.ActualHeight * .75;
            var size = below ? Math.Min(maxHeight, Math.Max(200, _body.ActualHeight * .5)) : sideWidth;
            Position(panel);
            Position(resizer.ResizeHandle);
            size = resizer.ArrangeResizeHandle(below, size, below ? maxHeight : maxWidth);
            panel.Width = below ? double.NaN : size;
            panel.Height = below ? size : double.NaN;
            panel.Margin = below ? new Thickness(0, gap, 0, 0) : new Thickness(gap, 0, 0, 0);

            void Position(FrameworkElement element)
            {
                Grid.SetRow(element, below ? 1 : 0);
                Grid.SetColumn(element, below ? 0 : 1);
                Grid.SetColumnSpan(element, below ? 2 : 1);
            }
        }
    }

    public IReadOnlyList<string> ActiveJobs()
    {
        var jobs = new List<string>();
        if (_connection is not null) jobs.Add("SSH");
        if (_sharing is not null) jobs.Add("MCP");
        if (_browser?.Transferring == true) jobs.Add("SFTP");
        if (_outputLog is not null) jobs.Add(UiText.Get("SshLogTitle", "SSH output log"));
        return jobs;
    }
    public void ReportError(string message) => SetStatus(message);

    private void SetStatus(string message, bool showInToolbar = true)
    {
        _status.Text = message;
        _status.Visibility = showInToolbar ? Visibility.Visible : Visibility.Collapsed;
        AppToolTipService.SetToolTip(_status, message);
    }

    internal void Rename(string name)
    {
        if (!(Profile with { Name = name }).IsValid()) return;
        Profile = Profile with { Name = name };
        _host.RefreshSshHeaders();
    }

    private void Update()
    {
        if (_closed) return;
        _address.Text = Profile.DisplayAddress();
        AppToolTipService.SetToolTip(_address, _address.Text);
        if (_failure is not null) ReportError(_failure);
        else if (_logError is not null && (_session is not null || _connection is null)) ReportError(_logError);
        else if (_session is not null) SetStatus(UiText.Get("SshConnected", "Connected"), showInToolbar: false);
        else SetStatus(_connection is not null ? UiText.Get("SshConnecting", "Connecting…") :
            UiText.Get("SshDisconnected", "Disconnected"));
        _toolbar.SetIndicator(Indicator);
        SshTool.Set(_connect, _attempted ? SshTool.Reconnect : SshTool.Connect, ConnectLabel, _attempted ? "" : "Connect");
        _connect.IsEnabled = CanConfigure;
        _commands.IsEnabled = _files.IsEnabled = CanBrowseFiles;
        _agent.IsEnabled = _files.IsEnabled;
        UpdateLogButtons();
        _disconnect.IsEnabled = _connection is not null;
        var connecting = _connection is not null && _session is null;
        SshTool.Set(_disconnect, connecting ? SshTool.Cancel : SshTool.Disconnect,
            connecting ? UiText.Get("DialogCancel", "Cancel") : UiText.Get("SshDisconnect", "Disconnect"));
        RefreshHeader();
    }

    public void SetTabState(bool visible, bool active)
    {
        var wasVisible = Visibility == Visibility.Visible;
        if (visible == wasVisible && active == _terminal.Active) return;
        _terminal.Active = active;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && !wasVisible)
        {
            var restored = active && _commandPanel?.RestoreFocus() == true;
            UpdateTerminal(focus: active && !restored);
        }
    }

    // Theme and settings notifications do not mean the user selected the console.
    private void ApplyAppearance() => UpdateTerminal(focus: false);

    private void UpdateTerminal(bool focus)
    {
        if (_closed) return;
        try { _terminal.Apply(focus); }
        catch (Exception ex) { Fail(ex); }
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) =>
        _closed || !_terminal.Active ? Task.FromResult(ContentDialogResult.None) :
            _dialogs.ShowAsync(() => dialog.ShowAsync().AsTask());

    private async Task ShowConnectionAsync()
    {
        // The dialog gate alone ends before the previous SFTP client drains.
        // Guard both entry points until this request has committed its login.
        if (!CanConfigure || HasDialog || _closed || !_terminal.Active) return;
        _changingProfile = true;
        _connect.IsEnabled = false;
        try
        {
            var form = new SshConnectionForm(_host, _store, Profile);
            form.Panel.Children.Insert(0, form.Shortcuts);
            var dialog = SshUi.Dialog(this, TabLabel, SshUi.Scroll(this, form.Panel), ConnectLabel);
            dialog.DefaultButton = ContentDialogButton.Primary;
            dialog.SecondaryButtonText = _connection is null ? UiText.Get("SerialTabApply", "Apply") : "";
            void UpdateButtons()
            {
                dialog.IsPrimaryButtonEnabled = form.CanConnect;
                dialog.IsSecondaryButtonEnabled = form.Profile.IsValid();
            }
            form.Changed += UpdateButtons;
            UpdateButtons();
            var result = await ShowDialogAsync(dialog);
            var login = form.TakeLogin();
            var next = form.Profile;
            if (result == ContentDialogResult.None || _closed || !next.IsValid()) return;
            if (_connection is not null)
            {
                _connection.Cancel();
                _commands.IsEnabled = _files.IsEnabled = false;
                await _running;
                if (_closed || !_terminal.Active || _connection is not null) return;
            }
            if (Profile.Address != next.Address)
            {
                // A previous shell's output must never appear under a different login.
                _find.IsEnabled = false;
                _terminal.Clear();
                _terminal.View.Visibility = Visibility.Collapsed;
                _hint.Visibility = Visibility.Visible;
                _attempted = false;
                _lastLogPath = null;
                _logError = null;
            }
            Profile = next;
            _failure = null;
            Update();
            _host.RefreshSshHeaders();
            if (result == ContentDialogResult.Primary) Connect(login);
        }
        catch (Exception ex) { ReportError(ex.Message); }
        finally
        {
            _changingProfile = false;
            if (!_closed) _connect.IsEnabled = CanConfigure;
        }
    }

    internal void Connect(SshLogin login)
    {
        if (_connection is not null || _closed) return;
        _connection = new();
        _failure = null;
        _logError = null;
        _attempted = true;
        Update();
        _running = RunAsync(Profile, login, _connection.Token);
    }

    private async Task RunAsync(SshProfile profile, SshLogin login, CancellationToken token)
    {
        var secret = login.Secret;
        var savePassword = login.Save;
        try
        {
            _hint.Visibility = Visibility.Collapsed;
            await InitializeTerminalAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            UpdateTerminal(focus: true);
            string? savedPin = null;
            if (login.UseSaved)
            {
                try { (secret, savedPin) = await Task.Run(() => _store.ReadPasswordAsync(profile, token), token); }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    _failure = UiText.Get("SshPasswordReadFailed", "Cannot use the saved password. Enter it again.");
                    return;
                }
            }
            login = default;
            // Like automatic retries, a saved login must never follow a host key replacement.
            _session = await OpenAsync(savedPin, token);
            while (true)
            {
                var pin = _session.HostFingerprint;
                var lost = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    _terminal.Start(_session);
                    Update();
                    _ = RememberConnectionAsync(_session, savePassword ? secret : null);
                    savePassword = false;
                    try { await Task.Run(() => _session.RunAsync(ReceiveOutputAsync, token), token); }
                    catch (Exception ex) when (SshSession.IsNetworkError(ex) && !token.IsCancellationRequested)
                    {
                        if (!_host.SshSettings.Reconnect) throw;
                        lost = true;
                    }
                    // A normal shell exit leaves the SSH transport open.
                    lost |= !_session.TransportConnected;
                }
                finally { await EndSessionAsync(); }
                if (!lost || !_host.SshSettings.Reconnect || token.IsCancellationRequested) break;

                using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                _retry = retry;
                retry.CancelAfter(TimeSpan.FromMinutes(2));
                Update();
                try
                {
                    while (_session is null)
                    {
                        var seconds = _host.SshSettings.RetrySeconds;
                        SetStatus(UiText.Format("SshRetryWait", "Reconnecting in {0} s…", seconds));
                        await Task.Delay(TimeSpan.FromSeconds(seconds), retry.Token);
                        SetStatus(UiText.Get("SshConnecting", "Connecting…"));
                        try { _session = await OpenAsync(pin, retry.Token); }
                        catch (Exception ex) when (SshSession.IsNetworkError(ex)) { }
                    }
                }
                catch (OperationCanceledException) when (retry.IsCancellationRequested)
                {
                    if (!token.IsCancellationRequested && _host.SshSettings.Reconnect)
                        _failure = UiText.Get("SshRetryTimeout", "Reconnection timed out.");
                    break;
                }
                finally { _retry = null; }
            }

            Task<SshSession> OpenAsync(string? pin, CancellationToken cancel)
            {
                var (columns, rows) = (_terminal.Columns, _terminal.Rows);
                return Task.Run(() => SshSession.ConnectAsync(profile, secret, _store, ConfirmKeyAsync,
                    columns, rows, cancel, pin), cancel);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _failure = ex.Message; }
        finally
        {
            secret = "";
            await StopLogAsync();
            _connection?.Dispose();
            _connection = null;
            Update();
        }
    }

    private async Task EndSessionAsync()
    {
        var session = _session;
        _session = null;
        _toolbar.SetIndicator(Indicator);
        SelectPanel(null);
        _agent.IsEnabled = false;
        UpdateLogButtons();
        _commands.IsEnabled = _files.IsEnabled = _connect.IsEnabled = false;
        await StopAgentAsync();
        if (_commandPanel is not null)
        {
            _body.Children.Remove(_commandPanel.ResizeHandle);
            _body.Children.Remove(_commandPanel);
            _commandPanel = null;
        }
        try { _terminal.Stop(); }
        catch (Exception ex) { _failure ??= ex.Message; }
        if (_browser is { } browser)
        {
            _browser = null;
            _body.Children.Remove(browser.Panel);
            _body.Children.Remove(browser.ResizeHandle);
            _layout.Children.Remove(browser.Footer);
            try { await browser.StopAsync(); }
            catch (Exception ex) { _failure ??= ex.Message; }
        }
        try { if (session is not null) await Task.Run(session.Dispose); }
        catch (Exception ex) { _failure ??= ex.Message; }
    }

    // Start recording only after the verified, authenticated shell is attached.
    // A slow or unwritable history file must not hold up terminal input/output.
    private async Task RememberConnectionAsync(SshSession session, string? password)
    {
        if (password is not null)
        {
            try
            {
                await Task.Run(() => _store.SavePasswordAsync(session.Profile, password, session.HostFingerprint, CancellationToken.None));
            }
            catch
            {
                if (!_closed && _session == session)
                    ReportError(UiText.Get("SshPasswordSaveFailed", "Connected. Could not save password."));
            }
        }
        try { await Task.Run(() => _store.RememberConnectionAsync(session.Profile, CancellationToken.None)); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("SSH.Recent", ex);
            if (!_closed && _session == session)
                ReportError(UiText.Get("SshRecentWriteFailed", "Connected. Could not save recent connection."));
        }
    }

    private void Fail(Exception ex)
    {
        _failure = ex.Message;
        _connection?.Cancel();
        Update();
    }

    private Task<bool> ConfirmKeyAsync(HostKeyPrompt prompt, CancellationToken token) =>
        SshUi.ConfirmHostAsync(_queue, this, prompt, token, () => !_closed && _terminal.Active);

    public async Task ShutdownTabAsync()
    {
        _closed = true;
        _connection?.Cancel();
        await StopLogAsync();
        try { await _running.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { /* Cleanup continues on the connection worker. */ }
        _terminal.Close();
    }
}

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
    private readonly Button _connect = SshUi.Button(UiText.Get("ActionConnect", "Connect"), "SshConnect");
    private readonly Button _disconnect = SshUi.Button(UiText.Get("SshDisconnect", "Disconnect"), "SshDisconnect");
    private SshTerminal _terminal;
    private readonly Button _files = SshUi.Button(UiText.Get("SftpFiles", "Files"), "SftpFiles");
    private RemoteFileBrowser? _browser;
    private readonly Grid _layout = new() { Padding = new Thickness(4), RowSpacing = 4, ColumnSpacing = 4 };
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
        _commands.Click += async (_, _) => await ToggleCommandsAsync();
        _address.FontSize = _status.FontSize = _connect.FontSize;
        var toolbar = SshUi.WithActions(_address, _status, _find, _connect, _commands, _files, _log, _logFolder, _disconnect);
        var layout = _layout;
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var bar = new Border { Style = SshUi.Style("CompactToolbarBorderStyle"), Child = toolbar };
        Grid.SetColumnSpan(bar, 2);
        layout.Children.Add(bar);
        Grid.SetRow(_terminal.View, 1);
        _terminal.View.Visibility = Visibility.Collapsed;
        layout.Children.Add(_terminal.View);
        Grid.SetRow(_hint, 1);
        layout.Children.Add(_hint);
        Content = layout;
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
            Grid.SetRow(replacement.View, 1);
            _layout.Children.Remove(previous.View);
            _layout.Children.Add(replacement.View);
            _terminal = replacement;
            previous.Close();
        }
        _terminal.View.Visibility = Visibility.Visible;
        await _terminal.InitializeAsync();
        _find.IsEnabled = true;
    }

    private void ToggleFiles()
    {
        if (_session is null || _closed || _connection is not { IsCancellationRequested: false }) return;
        if (_commandPanel is not null) _commandPanel.Visibility = Visibility.Collapsed;
        if (_browser is not null) { _browser.Toggle(); return; }
        _browser = new(_host, this, _session);
        Grid.SetRow(_browser.Panel, 1);
        Grid.SetColumn(_browser.Panel, 1);
        Grid.SetRow(_browser.Footer, 2);
        Grid.SetColumnSpan(_browser.Footer, 2);
        _layout.Children.Add(_browser.Panel);
        _layout.Children.Add(_browser.Footer);
        _browser.Open();
    }

    public IReadOnlyList<string> ActiveJobs()
    {
        var jobs = new List<string>();
        if (_connection is not null) jobs.Add("SSH");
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
        _connect.Content = _attempted ? UiText.Get("SshReconnect", "Reconnect") : UiText.Get("ActionConnect", "Connect");
        _connect.IsEnabled = CanConfigure;
        _commands.IsEnabled = _files.IsEnabled = _session is not null && _connection is { IsCancellationRequested: false };
        UpdateLogButtons();
        _disconnect.IsEnabled = _connection is not null;
        _disconnect.Content = _connection is not null && _session is null ?
            UiText.Get("DialogCancel", "Cancel") : UiText.Get("SshDisconnect", "Disconnect");
        RefreshHeader();
    }

    public void SetTabState(bool visible, bool active)
    {
        var wasVisible = Visibility == Visibility.Visible;
        if (visible == wasVisible && active == _terminal.Active) return;
        _terminal.Active = active;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && !wasVisible) ApplyAppearance();
    }

    private void ApplyAppearance()
    {
        if (_closed) return;
        try { _terminal.Apply(); }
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
            var dialog = SshUi.Dialog(this, TabLabel, SshUi.Scroll(this, form.Panel), _connect.Content.ToString()!);
            dialog.DefaultButton = ContentDialogButton.Primary;
            dialog.SecondaryButtonText = _connection is null ? UiText.Get("SerialTabApply", "Apply") : "";
            form.Changed += () => dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = form.Profile.IsValid();
            var result = await ShowDialogAsync(dialog);
            var secret = form.TakeSecret();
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
            if (result == ContentDialogResult.Primary) Connect(secret);
        }
        catch (Exception ex) { ReportError(ex.Message); }
        finally
        {
            _changingProfile = false;
            if (!_closed) _connect.IsEnabled = CanConfigure;
        }
    }

    internal void Connect(string secret)
    {
        if (_connection is not null || _closed) return;
        _connection = new();
        _failure = null;
        _logError = null;
        _attempted = true;
        Update();
        _running = RunAsync(Profile, secret, _connection.Token);
    }

    private async Task RunAsync(SshProfile profile, string secret, CancellationToken token)
    {
        try
        {
            _hint.Visibility = Visibility.Collapsed;
            await InitializeTerminalAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            ApplyAppearance();
            _session = await OpenAsync(null, token);
            while (true)
            {
                var pin = _session.HostFingerprint;
                var lost = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    _terminal.Start(_session);
                    Update();
                    _ = RememberConnectionAsync(_session);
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
        UpdateLogButtons();
        _commands.IsEnabled = _files.IsEnabled = _connect.IsEnabled = false;
        if (_commandPanel is not null)
        {
            _layout.Children.Remove(_commandPanel);
            _commandPanel = null;
        }
        try { _terminal.Stop(); }
        catch (Exception ex) { _failure ??= ex.Message; }
        if (_browser is { } browser)
        {
            _browser = null;
            _layout.Children.Remove(browser.Panel);
            _layout.Children.Remove(browser.Footer);
            try { await browser.StopAsync(); }
            catch (Exception ex) { _failure ??= ex.Message; }
        }
        try { if (session is not null) await Task.Run(session.Dispose); }
        catch (Exception ex) { _failure ??= ex.Message; }
    }

    // Start recording only after the verified, authenticated shell is attached.
    // A slow or unwritable history file must not hold up terminal input/output.
    private async Task RememberConnectionAsync(SshSession session)
    {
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

    private Task<bool> ConfirmKeyAsync(HostKeyPrompt prompt, CancellationToken token)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || _closed || !_terminal.Active) { answer.TrySetResult(false); return; }
                var changed = prompt.Previous is not null;
                var message = prompt.Endpoint + "\n\n" + (changed ?
                    UiText.Get("SshChangedWarning", "Possible impersonation. Verify both fingerprints with the device owner before replacing the key.") +
                    "\n\n" + UiText.Get("SshPrevious", "Previous key") + "\n" + prompt.Previous + "\n\n" :
                    UiText.Get("SshFirstWarning", "Compare this fingerprint with the device before trusting it.") + "\n\n") +
                    UiText.Get("SshOffered", "Presented key") + "\n" + prompt.Fingerprint;
                var dialog = SshUi.Dialog(this, changed ? UiText.Get("SshChanged", "SSH host key changed") :
                    UiText.Get("SshVerify", "Verify SSH host key"),
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    changed ? UiText.Get("SshReplace", "Replace verified key") : UiText.Get("SshTrust", "Trust and connect"));
                answer.TrySetResult(await ShowDialogAsync(dialog) == ContentDialogResult.Primary);
            }
            catch (Exception ex) { answer.TrySetException(ex); }
        })) answer.TrySetResult(false);
        return answer.Task.WaitAsync(token);
    }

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

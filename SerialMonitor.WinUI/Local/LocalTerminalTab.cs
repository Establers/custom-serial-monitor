using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab : UserControl, IConnectionTab
{
    private readonly SerialTabWindow _host;
    private readonly DialogGate _dialogs;
    private readonly Grid _body = new();
    private readonly TextBlock _status = new()
    {
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(5, 0, 0, 0), FontSize = 12
    };
    private readonly TextBlock _hint = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, Opacity = .8, MaxWidth = 440, Margin = new Thickness(12)
    };
    private readonly Button _find = SshTool.Create("LocalSearch", SshTool.Search, UiText.Get("SshSearch", "Find in terminal"));
    private readonly Button _action = SshUi.Button("", "LocalAction");
    private readonly Button _resume = SshUi.Button(UiText.Get("TerminalResumeInput", "Resume input"), "ResumeTerminalInput");
    private TerminalSurface _terminal;
    private CancellationTokenSource? _lifetime;
    private Task _running = Task.CompletedTask;
    private Task<int>? _worker;
    private bool _closed, _hasOutput, _applying;
    private string? _failure;

    internal LocalProfile Profile { get; private set; }
    internal string Status => _status.Text;
    internal string Indicator { get; private set; } = "SerialTabIdleStyle";
    public FrameworkElement Page => this;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public string TabLabel => Profile.Caption;
    public bool HasDialog => _dialogs.IsActive;

    internal LocalTerminalTab(SerialTabWindow host, LocalProfile profile)
    {
        (_host, Profile) = (host, profile);
        _dialogs = new(ex => ReportError(ex.Message));
        _terminal = CreateTerminal();
        _find.Click += (_, _) =>
        {
            try { _terminal.Find(); }
            catch (Exception ex) { ReportError(ex.Message); }
        };
        _action.Click += async (_, _) => await ToggleShellAsync();
        AppToolTipService.SetToolTip(_resume, UiText.Get("TerminalResumeHint", "Check the incomplete command before resuming."));
        _resume.Click += (_, _) =>
        {
            if (_live?.ResumeInput() != true)
            {
                ReportError(UiText.Get("TerminalInputWaiting", "Wait for pending input to finish, then try again."));
                return;
            }
            _live.Resize(_terminal.Columns, _terminal.Rows);
            Update(UiText.Get("LocalRunning", "Running"), "SerialTabConnectedStyle");
            _terminal.FocusConsole();
        };
        var layout = new Grid { Padding = new Thickness(4), RowSpacing = 4 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(new Border
        {
            Style = SshUi.Style("CompactToolbarBorderStyle"), Child = WithActions(_status, NewTerminalTools(), _find, _resume, _action, ControlButton())
        });
        Grid.SetRow(_body, 1);
        _body.Children.Add(_terminal.View);
        _body.Children.Add(_hint);
        layout.Children.Add(_body);
        Content = layout;
        _host.TerminalPolicy.PropertyChanged += PolicyStateChanged;
        _ = RefreshAccessAfterLoadAsync();
        ActualThemeChanged += (_, _) => ApplyAppearance();
        Update(UiText.Get("LocalReady", "Ready"));
    }

    private static string StopLabel => UiText.Get("LocalStop", "Stop terminal");
    private static string StopWarning => UiText.Get("LocalStopWarning", "This will also stop programs attached to this terminal.");
    private TerminalSurface CreateTerminal() => new(_host, TerminalKind.Local, action => _host.TerminalTabCommand(this, action switch
    {
        "NextTab" => "next", "PreviousTab" => "previous", "NewSerialTab" => "new",
        "ReopenSerialTab" => "reopen", _ => null
    }), ReportError, Fail);

    public IReadOnlyList<string> ActiveJobs() => _lifetime is null ? Array.Empty<string>() : new[] { Profile.Shell.Name };

    internal void Rename(string name)
    {
        Profile = Profile with { Name = name };
        _local?.Grant.Rename(TabLabel);
        _remote?.Grant.Rename(TabLabel);
        RefreshHeader();
    }

    public void SetTabState(bool visible, bool active)
    {
        if (visible == (Visibility == Visibility.Visible) && active == _terminal.Active) return;
        var entering = active && !_terminal.Active;
        _terminal.Active = active;
        SshUi.SetTabVisibility(this, visible, _terminal.View);
        if (visible) ApplyAppearance(entering);
    }

    internal void ApplyAppearance(bool focus = false)
    {
        if (_closed) return;
        try { _terminal.Apply(focus); }
        catch (Exception ex) { Fail(ex); }
    }

    public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) =>
        _closed || !_terminal.Active ? Task.FromResult(ContentDialogResult.None) :
            _dialogs.ShowAsync(() => dialog.ShowAsync().AsTask());

    public async Task ShowTabSettingsAsync()
    {
        if (_closed || HasDialog || _applying) return;
        try
        {
            var form = new LocalTerminalForm(_host, Profile);
            var active = _lifetime is not null;
            if (active) form.Panel.Children.Add(new TextBlock { Text = StopWarning, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            var dialog = Dialog(this, UiText.Get("TabLocal", "Terminal"), Scroll(this, form.Panel),
                active ? UiText.Get("LocalRestart", "Restart terminal") : UiText.Get("LocalOpen", "Open"));
            form.Attach(dialog, () => !_closed);
            void Validate() => dialog.IsPrimaryButtonEnabled = form.Profile is not null;
            form.Changed += Validate;
            Validate();
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || form.Profile is not { } profile) return;
            _applying = true;
            try
            {
                Stop();
                await _running;
            }
            finally { _applying = false; }
            if (_closed) return;
            if (_worker is { IsCompleted: false }) { ReportError(StillStopping); return; }
            Profile = profile;
            Start();
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private void Update(string message, string indicator = "SerialTabIdleStyle")
    {
        if (_closed) return;
        Indicator = indicator;
        var running = _lifetime is not null;
        var paused = _live is { InputPaused: true, AcceptingInput: true };
        _status.Text = paused ? message : $"{Profile.Shell.Name} · {message}";
        AppToolTipService.SetToolTip(_status, $"{Status}\n{Profile.Shell.Executable}\n{Profile.WorkingDirectory}");
        _find.IsEnabled = _hasOutput && _terminal.CanReuse;
        _resume.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        UpdateAccess();
        _action.IsEnabled = _lifetime?.IsCancellationRequested != true;
        var action = running ? StopLabel : UiText.Get("LocalStart", "Start terminal");
        SshTool.Set(_action, running ? SshTool.Stop : SshTool.Commands, action, action);
        _hint.Text = _failure ?? Profile.WorkingDirectory;
        _hint.Visibility = running || _hasOutput ? Visibility.Collapsed : Visibility.Visible;
        _terminal.View.Visibility = running || _hasOutput ? Visibility.Visible : Visibility.Collapsed;
        RefreshHeader();
    }

    public void ReportError(string message) => Update(message, "SerialTabFaultStyle");

    private void Fail(Exception exception)
    {
        Revoke();
        _failure = exception.Message;
        _lifetime?.Cancel();
        ReportError(_failure);
    }

    private void Stop()
    {
        if (_lifetime is null) return;
        Revoke();
        _lifetime.Cancel();
        Update(UiText.Get("LocalStopping", "Stopping…"), "SerialTabWaitingStyle");
    }

    private static string StillStopping => UiText.Get("TerminalStillStopping", "The previous terminal is still stopping. Try again shortly.");

    private async Task ToggleShellAsync()
    {
        if (_closed || _applying || HasDialog) return;
        try
        {
            if (_lifetime is null) { Start(); return; }
            var current = _lifetime;
            var confirm = Dialog(this, UiText.Get("LocalStopTitle", "Stop the terminal?"), StopWarning, StopLabel);
            if (await ShowDialogAsync(confirm) == ContentDialogResult.Primary && _lifetime == current)
                Stop();
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    internal void Start()
    {
        if (_closed || _applying || _lifetime is not null || HasDialog) return;
        if (_worker is { IsCompleted: false }) { ReportError(StillStopping); return; }
        _lifetime = new();
        _failure = null;
        _running = RunAsync(_lifetime.Token);
    }

    private async Task RunAsync(CancellationToken token)
    {
        var final = UiText.Get("LocalStopped", "Stopped");
        try
        {
            if (!_terminal.CanReuse)
            {
                var old = _terminal;
                _terminal = CreateTerminal();
                _terminal.Active = old.Active;
                _body.Children.Remove(old.View);
                _body.Children.Insert(0, _terminal.View);
                old.Close();
            }
            _hasOutput = false;
            Update(UiText.Get("LocalStarting", "Starting…"), "SerialTabWaitingStyle");
            await _host.EnsureSshSettingsAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
            await _terminal.InitializeAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var code = await AttachShellAsync(token);
            _hasOutput = true;
            final = UiText.Format("LocalExit", "Exited with code {0}", code);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            // A renderer which timed out can still have queued output from the old shell.
            // Leave its last frame visible but force a fresh document on the next start.
            if (_hasOutput) _terminal.Retire();
            _failure ??= _hasOutput ? UiText.Get("TerminalRenderTimeout", "Display timed out. Final output may be incomplete.") :
                UiText.Get("TerminalTimeout", "The operation timed out. Try again.");
        }
        catch (DirectoryNotFoundException) { _failure = UiText.Get("LocalMissing", "Check the starting folder in tab settings."); }
        catch (Exception ex) { _failure ??= ex.Message; }
        finally
        {
            _live = null;
            Revoke();
            try { _terminal.Stop(); }
            catch (Exception ex) { _failure ??= ex.Message; }
            _lifetime?.Dispose();
            _lifetime = null;
            if (_failure is null) Update(final);
            else ReportError(_failure);
        }
    }

    private async Task<int> AttachShellAsync(CancellationToken token)
    {
        var session = new LocalTerminalSession();
        var surface = _terminal;
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task RenderAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
        {
            await attached.Task.WaitAsync(cancel).ConfigureAwait(false);
            await surface.RenderAsync(bytes, cancel).ConfigureAwait(false);
        }

        var run = _worker = session.RunAsync(Profile, surface.Columns, surface.Rows, RenderAsync, token);
        try
        {
            await Task.WhenAny(session.Started, run).WaitAsync(TimeSpan.FromSeconds(10), token);
            token.ThrowIfCancellationRequested();
            if (session.Started.IsCompletedSuccessfully)
            {
                // Do not enable xterm input before the native pipes accept it.
                surface.Start(session);
                _live = session;
                AccessChanged();
                attached.SetResult();
                session.Resize(surface.Columns, surface.Rows);
                _hasOutput = true;
                Update(UiText.Get("LocalRunning", "Running"), "SerialTabConnectedStyle");
                surface.Apply(focus: true);
            }
            return await run.WaitAsync(token);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                _lifetime?.Cancel();
                attached.TrySetCanceled();
                // A blocked driver or network folder must not hold up the UI or allow a
                // competing replacement. The original worker owns its handles until it exits.
                try { await run.WaitAsync(TimeSpan.FromSeconds(4)); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (TimeoutException) when (!run.IsCompleted)
                {
                    _failure ??= StillStopping;
                    _ = ObserveCleanupAsync(run);
                }
            }
        }
    }

    private static async Task ObserveCleanupAsync(Task worker)
    {
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.DelayedCleanup", ex); }
    }

    public async Task ShutdownTabAsync()
    {
        _closed = true;
        Access.Changed -= AccessChanged;
        _host.TerminalPolicy.PropertyChanged -= PolicyStateChanged;
        _flyout.Hide();
        Revoke();
        _lifetime?.Cancel();
        try { await Task.WhenAll(_running, _withdrawn).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("LocalTerminal.Shutdown", ex); }
        _terminal.Close();
    }
}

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
    private TerminalSurface _terminal;
    private CancellationTokenSource? _lifetime;
    private Task _running = Task.CompletedTask;
    private bool _closed, _hasOutput;
    private string? _failure;

    internal LocalProfile Profile { get; private set; }
    internal string Status => _status.Text;
    internal string Indicator { get; private set; } = "SerialTabIdleStyle";
    public FrameworkElement Page => this;
    public Action RefreshHeader { get; set; } = static () => { };
    public Action ReleaseHeader { get; set; } = static () => { };
    public string TabLabel => $"{UiText.Get("TabLocal", "Local terminal")} · {Profile.Caption}";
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
        _action.Click += async (_, _) =>
        {
            if (_lifetime is null) { Start(); return; }
            var current = _lifetime;
            var confirm = Dialog(this, UiText.Get("LocalStopTitle", "Stop the shell?"), StopWarning, StopLabel);
            if (await ShowDialogAsync(confirm) == ContentDialogResult.Primary && _lifetime == current)
                Stop();
        };
        var layout = new Grid { Padding = new Thickness(4), RowSpacing = 4 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(new Border
        {
            Style = SshUi.Style("CompactToolbarBorderStyle"), Child = WithActions(_status, _find, _action)
        });
        Grid.SetRow(_body, 1);
        _body.Children.Add(_terminal.View);
        _body.Children.Add(_hint);
        layout.Children.Add(_body);
        Content = layout;
        ActualThemeChanged += (_, _) => ApplyAppearance();
        Update(UiText.Get("LocalReady", "Ready"));
    }

    private static string StopLabel => UiText.Get("LocalStop", "Stop shell");
    private static string StopWarning => UiText.Get("LocalStopWarning", "This will also stop programs attached to this shell.");
    private TerminalSurface CreateTerminal() => new(_host, TerminalKind.Local, action => _host.TerminalTabCommand(this, action switch
    {
        "NextTab" => "next", "PreviousTab" => "previous", "NewSerialTab" => "new",
        "ReopenSerialTab" => "reopen", _ => null
    }), ReportError, Fail);

    public IReadOnlyList<string> ActiveJobs() => _lifetime is null ? Array.Empty<string>() : new[] { Profile.Shell.Name };

    internal void Rename(string name)
    {
        Profile = Profile with { Name = name };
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
        if (_closed || HasDialog) return;
        try
        {
            var form = new LocalTerminalForm(_host, Profile);
            var active = _lifetime is not null;
            if (active) form.Panel.Children.Add(new TextBlock { Text = StopWarning, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            var dialog = Dialog(this, UiText.Get("TabLocal", "Local terminal"), Scroll(this, form.Panel),
                active ? UiText.Get("LocalRestart", "Restart shell") : UiText.Get("LocalOpen", "Open"));
            void Validate() => dialog.IsPrimaryButtonEnabled = form.Profile is not null;
            form.Changed += Validate;
            Validate();
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || form.Profile is not { } profile) return;
            Stop();
            await _running;
            if (_closed) return;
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
        _status.Text = $"{Profile.Shell.Name} · {message}";
        AppToolTipService.SetToolTip(_status, $"{Status}\n{Profile.Shell.Executable}\n{Profile.WorkingDirectory}");
        _find.IsEnabled = _hasOutput && _terminal.CanReuse;
        _action.IsEnabled = _lifetime?.IsCancellationRequested != true;
        var action = running ? StopLabel : UiText.Get("LocalStart", "Start shell");
        SshTool.Set(_action, running ? SshTool.Stop : SshTool.Commands, action, action);
        _hint.Text = _failure ?? Profile.WorkingDirectory;
        _hint.Visibility = running || _hasOutput ? Visibility.Collapsed : Visibility.Visible;
        _terminal.View.Visibility = running || _hasOutput ? Visibility.Visible : Visibility.Collapsed;
        RefreshHeader();
    }

    public void ReportError(string message) => Update(message, "SerialTabFaultStyle");

    private void Fail(Exception exception)
    {
        _failure = exception.Message;
        _lifetime?.Cancel();
        ReportError(_failure);
    }

    private void Stop()
    {
        if (_lifetime is null) return;
        _lifetime.Cancel();
        Update(UiText.Get("LocalStopping", "Stopping…"), "SerialTabWaitingStyle");
    }

    internal void Start()
    {
        if (_closed || _lifetime is not null || HasDialog) return;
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
            await _host.EnsureSshSettingsAsync().WaitAsync(token);
            await _terminal.InitializeAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var session = new LocalTerminalSession();
            _terminal.Start(session);
            var run = session.RunAsync(Profile, _terminal.Columns, _terminal.Rows, _terminal.RenderAsync, token);
            try
            {
                await Task.WhenAny(session.Started, run);
                if (session.AcceptingInput && !token.IsCancellationRequested)
                {
                    session.Resize(_terminal.Columns, _terminal.Rows);
                    _hasOutput = true;
                    Update(UiText.Get("LocalRunning", "Running"), "SerialTabConnectedStyle");
                    _terminal.Apply(focus: true);
                }
            }
            catch (Exception ex) { Fail(ex); }
            var code = await run;
            _hasOutput = true;
            final = UiText.Format("LocalExit", "Exited with code {0}", code);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (DirectoryNotFoundException) { _failure = UiText.Get("LocalMissing", "Check the starting folder in tab settings."); }
        catch (Exception ex) { _failure ??= ex.Message; }
        finally
        {
            try { _terminal.Stop(); }
            catch (Exception ex) { _failure ??= ex.Message; }
            _lifetime?.Dispose();
            _lifetime = null;
            if (_failure is null) Update(final);
            else ReportError(_failure);
        }
    }

    public async Task ShutdownTabAsync()
    {
        _closed = true;
        _lifetime?.Cancel();
        try { await _running.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("LocalTerminal.Shutdown", ex); }
        _terminal.Close();
    }
}

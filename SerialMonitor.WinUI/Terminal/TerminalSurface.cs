using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

internal interface ITerminalSession
{
    bool AcceptingInput { get; }
    bool TrySend(string data);
    bool TryPaste(string data);
    bool Resize(int columns, int rows);
    // SSH can finish independently of a final WebView acknowledgement.
    Task? ShellEnded => null;
}

internal enum TerminalKind { Ssh, Local }

internal sealed class TerminalSurface(SerialTabWindow host, TerminalKind kind, Action<string> shortcut,
    Action<string> report, Action<Exception> fail, SshDiagnosticLog.Tab? trace = null)
{
    private const string Url = "https://ssh.serialmonitor.local/ssh.html";
    internal static readonly IReadOnlyList<XtermFontOption> Fonts = MainViewModel.CreateXtermFontOptions();
    private readonly DispatcherQueue _queue = host.DispatcherQueue;
    private readonly SshTerminalStartup _startup = new();
    private readonly ClipboardCopySession _copy = new();
    private readonly WebViewEditMenu _menu = new();
    private TaskCompletionSource? _ack;
    private CoreWebView2? _core;
    private ITerminalSession? _session;
    private int _generation, _sequence;
    private bool _closed;
    internal WebView2 View { get; } = new() { Name = kind == TerminalKind.Local ? "LocalTerminal" : "SshTerminal" };
    internal int Columns { get; private set; } = 100;
    internal int Rows { get; private set; } = 32;
    internal bool Active
    {
        get;
        set
        {
            field = value;
            if (!value)
            {
                _copy.Cancel();
                _menu.Cancel();
            }
        }
    }

    internal bool CanReuse => _startup.CanReuse;
    internal void Retire() => _startup.Retire();
    internal Task InitializeAsync() => _startup.InitializeAsync(LoadAsync, TimeSpan.FromSeconds(20));

    private async Task LoadAsync()
    {
        var environment = await host.WebEnvironment;
        if (!CanReuse) return;
        await View.EnsureCoreWebView2Async(environment);
        if (!CanReuse) return;
        var core = _core = View.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsStatusBarEnabled = false;
        core.SetVirtualHostNameToFolderMapping("ssh.serialmonitor.local",
            Path.Combine(AppContext.BaseDirectory, "Assets", "xterm"), CoreWebView2HostResourceAccessKind.Deny);
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Url || !CanReuse || _startup.Ready;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.ProcessFailed += ProcessFailed;
        core.ContextMenuRequested += ContextMenuRequested;
        core.WebMessageReceived += Message;
        View.Source = new Uri(Url);
    }

    private void ContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (Active && CanReuse && View.IsLoaded)
            _menu.Show(View, args, action => Post(new { type = action, session = _session is null ? 0 : _generation }));
        else args.Handled = true;
    }

    private void ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args) =>
        HandleProcessFailure(args.ProcessFailedKind);

    private void HandleProcessFailure(CoreWebView2ProcessFailedKind failure)
    {
        if (CanReuse && failure == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            trace?.Record(SshStage.RendererUnresponsive);
        if (!CanReuse || !SshUi.LostWebViewDocument(failure)) return;
        _menu.Cancel();
        _startup.Retire();
        fail(new IOException("WebView2: " + failure));
    }

    private void Message(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!CanReuse || args.Source != Url) return;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var data = document.RootElement;
            var type = data.GetProperty("type").GetString();
            // The first PTY size must be measured using the same settings as the visible session.
            if (type == "requestSettings" && !_startup.Ready)
            {
                sender.PostWebMessageAsJson(JsonSerializer.Serialize(Appearance()));
                return;
            }
            if (type == "ready") { _startup.SignalReady(); return; }
            if (data.GetProperty("session").GetInt32() != (_session is null ? 0 : _generation)) return;
            switch (type)
            {
                case "viewChanged" when _session is LocalTerminalSession local:
                    local.ViewChanged();
                    break;
                case "resize":
                    Columns = data.GetProperty("cols").GetInt32();
                    Rows = data.GetProperty("rows").GetInt32();
                    _session?.Resize(Columns, Rows);
                    break;
                case "rendered" when data.GetProperty("sequence").GetInt32() == _sequence:
                    if (_ack?.TrySetResult() == true) trace?.Rendered();
                    break;
                case "copy" when Active:
                    _ = CopyAsync(data.GetProperty("data").GetString()!);
                    break;
                case "pasteTooLarge" when Active && _session is not null:
                    report(UiText.Format("SshPasteLimit", "Paste up to {0:N0} characters at a time.", SshSession.MaxPasteLength));
                    break;
                case "paste" when Active && _session is not null:
                    if (_session is LocalTerminalSession { InputPaused: true }) break;
                    var text = data.GetProperty("data").GetString()!;
                    if (text.Length != 0 && !_session.TryPaste(text) && _session.AcceptingInput)
                        report(_session is LocalTerminalSession ? InputWarning() :
                            UiText.Get("SshPasteBusy", "Paste skipped. Wait for the previous input to finish."));
                    break;
                case "reply" when _session is not null:
                case "input" when Active && _session is not null:
                    // Holding a key while paused must not rebuild the toolbar on every repeat.
                    if (type == "input" && _session is LocalTerminalSession { InputPaused: true }) break;
                    var bytes = data.GetProperty("data").GetString()!;
                    var queued = type == "reply" && _session is LocalTerminalSession localSession
                        ? localSession.TryReply(bytes) : _session.TrySend(bytes);
                    if (type == "input") trace?.Input(queued);
                    if (!queued && _session.AcceptingInput)
                    {
                        if (_session is LocalTerminalSession localTerminal)
                            report(localTerminal.InputPaused ? InputWarning() :
                                UiText.Get("TerminalReplyBusy", "Terminal response skipped. Input queue full."));
                        else fail(new IOException(UiText.Get("SshQueueFull", "Input limit reached. Connection stopped.")));
                    }
                    break;
                case "shortcut" when Active:
                    shortcut(data.GetProperty("action").GetString()!);
                    break;
            }
        }
        catch (Exception ex) { fail(ex); }
    }

    private static string InputWarning() =>
        UiText.Get("TerminalInputPaused", "Input paused. Check the incomplete line before resuming.");

    private async Task CopyAsync(string text)
    {
        using var request = _copy.TryBegin(text);
        if (request is null) return;
        try { await ClipboardTextCopy.CopyAsync(text, request.Token); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_copy.IsCurrent(request)) report(UiText.Get("SequenceTipsCopyFailed", "Could not copy. Please try again."));
        }
        finally { _copy.Complete(request); }
    }

    private void Post(object message)
    {
        if (!_startup.Ready || _core is null) throw new IOException("WebView2");
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch { _startup.Retire(); throw; }
    }

    private object Appearance()
    {
        var ui = host.SshSettings;
        var font = Fonts.FirstOrDefault(f => f.Family.ToString() == ui.Font) ?? Fonts.First(f => f.Family == XtermFontFamily.Consolas);
        var light = View.ActualTheme == ElementTheme.Light;
        // Same theme keys as WinUI's focused TextBox underline.
        var accentKey = light ? "SystemAccentColorDark1" : "SystemAccentColorLight2";
        return new
        {
            type = "settings", light,
            conptyBuild = kind == TerminalKind.Local ? Environment.OSVersion.Version.Build : 0,
            findAccent = Application.Current.Resources.TryGetValue(accentKey, out var accent) && accent is Windows.UI.Color color
                ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : null,
            fontSize = ui.Size, fontFamily = font.CssFontFamily, maxPasteLength = SshSession.MaxPasteLength,
            keywords = ui.Highlight ? new[] { ui.Errors, ui.Warnings, ui.Success, ui.Debug } : [],
            findText = UiText.Get("SshSearch", "Find in terminal"), matchCase = UiText.Get("SshMatchCase", "Match case"),
            previous = UiText.Get("SshPreviousMatch", "Previous"), next = UiText.Get("SshNextMatch", "Next"),
            close = UiText.Get("DialogCancel", "Cancel")
        };
    }

    internal void Apply(bool focus)
    {
        if (!_startup.Ready) return;
        Post(Appearance());
        if (focus && Active && View.Visibility == Visibility.Visible)
        {
            Post(new { type = "focus" });
            View.Focus(FocusState.Programmatic);
        }
    }

    internal void FocusConsole()
    {
        if (!Active || !CanReuse || !_startup.Ready || !View.IsLoaded || _session is null) return;
        try
        {
            View.Focus(FocusState.Programmatic);
            Post(new { type = "focusConsole", session = _generation });
        }
        catch (Exception ex) { report(ex.Message); }
    }

    internal void Find()
    {
        if (!_startup.Ready || !Active) return;
        View.Focus(FocusState.Programmatic);
        Post(new { type = "find" });
    }

    internal bool ClearForAddressChange(bool connecting)
    {
        if (_session is not null || !_startup.Ready) return false;
        // A stopped shell still has scrollback. Only generation zero has
        // never displayed a previous device's output.
        var keepEmpty = connecting && _generation == 0 && View.Visibility == Visibility.Visible;
        Post(new { type = "clear", keepEmpty });
        return keepEmpty;
    }

    internal void Start(ITerminalSession session)
    {
        _menu.Cancel();
        _copy.Cancel();
        _session = session;
        Post(new { type = "start", session = ++_generation });
        if (session.ShellEnded is { } ended) _ = ReleaseLastFrameAsync(session, ended);
    }

    private readonly TerminalScreenReader _screens = new();

    internal Task<string> ReadScreenAsync(LocalTerminalSession session, CancellationToken token) =>
        _screens.ReadAsync(() => QueueScreenRead(session, token), token);

    private Task<string> QueueScreenRead(LocalTerminalSession session, CancellationToken token)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
        {
            if (token.IsCancellationRequested || _session != session || !_startup.Ready || _core is null)
            {
                result.TrySetCanceled();
                return;
            }
            try
            {
                var raw = await _core.ExecuteScriptAsync($"terminalScreen({_generation})");
                if (token.IsCancellationRequested || _session != session || !_startup.Ready) result.TrySetCanceled();
                else result.TrySetResult(raw);
            }
            catch (Exception ex) { result.TrySetException(ex); }
        })) result.TrySetCanceled();
        return result.Task;
    }

    // Resume on the owning UI thread. Only release the matching shell's
    // already posted frame; a late close cannot acknowledge a new session.
    private async Task ReleaseLastFrameAsync(ITerminalSession session, Task ended)
    {
        await ended;
        if (_session == session) _ack?.TrySetResult();
    }

    // Live output waits for one render at a time. After EOF, the remaining
    // buffered bytes must still be posted in order before the stop message.
    internal Task RenderAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var generation = Volatile.Read(ref _generation);
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encoded = Convert.ToBase64String(bytes.Span);
        trace?.Queued();
        if (!_queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!CanReuse || token.IsCancellationRequested || generation != _generation || _session is null)
            {
                ack.TrySetCanceled();
                return;
            }
            try
            {
                _ack = ack;
                Post(new { type = "output", session = _generation, sequence = ++_sequence, bytes = encoded });
                trace?.Posted();
                if (_session?.ShellEnded?.IsCompleted == true) ack.TrySetResult();
            }
            catch (Exception ex) { ack.TrySetException(ex); }
        })) ack.TrySetCanceled();
        return ack.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
    }

    internal void Stop()
    {
        _menu.Cancel();
        _ack?.TrySetCanceled();
        _ack = null;
        if (_session is null) return;
        _session = null;
        if (_startup.Ready) Post(new { type = "stop", session = _generation });
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        _menu.Cancel();
        _copy.Cancel();
        _startup.Retire();
        _ack?.TrySetCanceled();
        try
        {
            if (_core is not null)
            {
                _core.WebMessageReceived -= Message;
                _core.ContextMenuRequested -= ContextMenuRequested;
                _core.ProcessFailed -= ProcessFailed;
            }
        }
        // A failed browser process can invalidate the COM objects even
        // before the tab is closed. Still release the control in that case.
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.WebViewUnsubscribe", ex); }
        try { View.Close(); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("Terminal.WebViewCleanup", ex); }
    }
}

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

internal sealed class SshTerminal(SerialTabWindow host, Action<string> shortcut, Action<Exception> fail)
{
    private const string Url = "https://ssh.serialmonitor.local/ssh.html";
    private readonly DispatcherQueue _queue = host.DispatcherQueue;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _ack;
    private Task? _initialization;
    private SshSession? _session;
    private int _generation, _sequence;
    private bool _closed;
    internal WebView2 View { get; } = new() { Name = "SshTerminal" };
    internal int Columns { get; private set; } = 100;
    internal int Rows { get; private set; } = 32;
    internal bool Active { get; set; }

    internal Task InitializeAsync() => _initialization ??= LoadAsync();

    private async Task LoadAsync()
    {
        var environment = await host.WebEnvironment;
        if (_closed) return;
        await View.EnsureCoreWebView2Async(environment);
        if (_closed) return;
        var core = View.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsStatusBarEnabled = false;
        core.SetVirtualHostNameToFolderMapping("ssh.serialmonitor.local",
            Path.Combine(AppContext.BaseDirectory, "Assets", "xterm"), CoreWebView2HostResourceAccessKind.Deny);
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Url || _ready.Task.IsCompleted;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.ProcessFailed += (_, _) => { if (!_closed) fail(new IOException("WebView2")); };
        core.WebMessageReceived += Message;
        View.Source = new Uri(Url);
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private void Message(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || args.Source != Url) return;
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var data = document.RootElement;
            var type = data.GetProperty("type").GetString();
            if (type == "ready") { _ready.TrySetResult(); return; }
            if (data.GetProperty("session").GetInt32() != (_session is null ? 0 : _generation)) return;
            switch (type)
            {
                case "resize":
                    Columns = data.GetProperty("cols").GetInt32();
                    Rows = data.GetProperty("rows").GetInt32();
                    _session?.Resize(Columns, Rows);
                    break;
                case "rendered" when data.GetProperty("sequence").GetInt32() == _sequence:
                    _ack?.TrySetResult();
                    break;
                case "input" when Active && _session is not null:
                    if (!_session.TrySend(data.GetProperty("data").GetString()!))
                        fail(new IOException(UiText.Get("SshQueueFull", "Input limit reached. Connection stopped.")));
                    break;
                case "shortcut" when Active:
                    shortcut(data.GetProperty("action").GetString()!);
                    break;
            }
        }
        catch (Exception ex) { fail(ex); }
    }

    private void Post(object message) => View.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    internal void Apply(UiSettings ui)
    {
        if (!_ready.Task.IsCompletedSuccessfully || _closed) return;
        var font = MainViewModel.CreateXtermFontOptions().FirstOrDefault(f => f.Family == ui.XtermFontFamily);
        Post(new { type = "settings", fontSize = ui.XtermFontSize, fontFamily = font?.CssFontFamily ?? "monospace",
            light = View.ActualTheme == ElementTheme.Light });
        if (Active && View.Visibility == Visibility.Visible)
        {
            Post(new { type = "focus" });
            View.Focus(FocusState.Programmatic);
        }
    }

    internal void Clear()
    {
        if (!_closed && _session is null && _ready.Task.IsCompletedSuccessfully)
            Post(new { type = "clear" });
    }

    internal void Start(SshSession session)
    {
        _session = session;
        Post(new { type = "start", session = ++_generation });
    }

    // Exactly one outstanding message. A slow renderer cannot accumulate an
    // unbounded DispatcherQueue or WebView2 message backlog.
    internal Task RenderAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encoded = Convert.ToBase64String(bytes.Span);
        if (!_queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed || token.IsCancellationRequested) { ack.TrySetCanceled(); return; }
            try
            {
                _ack = ack;
                Post(new { type = "output", session = _generation, sequence = ++_sequence, bytes = encoded });
            }
            catch (Exception ex) { ack.TrySetException(ex); }
        })) ack.TrySetCanceled();
        return ack.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
    }

    internal void Stop()
    {
        _ack?.TrySetCanceled();
        _ack = null;
        if (_session is null) return;
        _session = null;
        if (!_closed) Post(new { type = "stop", session = _generation });
    }

    internal void Close()
    {
        _closed = true;
        _ready.TrySetCanceled();
        if (View.CoreWebView2 is { } core) core.WebMessageReceived -= Message;
        View.Close();
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

// A surface owns one browser and the models open in it. A tab owns the SFTP
// snapshot and operations. Neither ownership changes when switching models.
internal sealed class MonacoSurface : IDisposable
{
    // Keep non-ASCII text such as Korean compact in WebView2 JSON messages.
    private static readonly JsonSerializerOptions MessageOptions = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private readonly Dictionary<string, RemoteEditorTab> _tabs = [];
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _url = "https://editor.serialmonitor.local/sftp-editor.html" +
        (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko" ? "?ko" : "");
    private CoreWebView2? _core;
    private readonly WebViewEditMenu _inputMenu = new();
    private bool _navigated, _disposed, _failed;
    internal WebView2 Web { get; } = new() { Name = "Editor", Visibility = Visibility.Collapsed };
    internal RemoteEditorTab? Current { get; private set; }
    internal bool Usable => !_disposed && !_failed;
    internal bool Available => Usable &&
        (Current is null || Current.Visibility == Visibility.Collapsed);

    internal MonacoSurface(SerialTabWindow host, Grid parent)
    {
        parent.Children.Add(Web);
        Web.LosingFocus += WebLosingFocus;
        _ = StartAsync(host);
    }

    private async Task StartAsync(SerialTabWindow host)
    {
        try
        {
            var environment = await host.WebEnvironment;
            if (_disposed) return;
            await Web.EnsureCoreWebView2Async(environment);
            if (_disposed) return;
            var core = _core = Web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping("editor.serialmonitor.local",
                Path.Combine(AppContext.BaseDirectory, "Assets", "xterm"), CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += NavigationStarting;
            core.NewWindowRequested += static (_, e) => e.Handled = true;
            core.PermissionRequested += static (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.ProcessFailed += ProcessFailed;
            core.ContextMenuRequested += InputMenuRequested;
            core.WebMessageReceived += Message;
            Web.Source = new Uri(_url);
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            RuntimeDiagnostics.RecordError("SFTP.EditorStart", ex);
            Fail();
        }
    }

    private void WebLosingFocus(UIElement sender, LosingFocusEventArgs args)
    {
        // LostFocus is queued and may run after a fast return and clipboard delivery.
        if (!args.Cancel && Current is { } tab && tab.Surface == this)
            tab.EditorLosingFocus(args.NewFocusedElement);
    }

    private void InputMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        args.Handled = true;
        if (Usable && !Available && Web.IsLoaded && args.ContextMenuTarget.IsEditable)
            _inputMenu.Show(Web, args);
    }

    internal void CloseInputMenu() => _inputMenu.Cancel();

    private void NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        args.Cancel = _disposed || _navigated || args.Uri != _url;
        if (!args.Cancel) _navigated = true;
    }

    private void ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args) =>
        HandleProcessFailure(args.ProcessFailedKind);

    private void HandleProcessFailure(CoreWebView2ProcessFailedKind kind)
    {
        if (SshUi.LostWebViewDocument(kind)) Fail();
    }

    private void Fail()
    {
        if (_disposed || _failed) return;
        _failed = true;
        CloseInputMenu();
        _ready.TrySetResult(false);
        foreach (var tab in _tabs.Values.ToArray()) tab.EditorFailed();
    }

    internal async Task EnsureReadyAsync()
    {
        if (!await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20)) || _disposed || _failed)
            throw new InvalidOperationException("Monaco");
    }

    internal void Attach(RemoteEditorTab tab) => _tabs.Add(tab.DocumentId, tab);

    internal void Present(RemoteEditorTab tab, Grid destination)
    {
        if (Current == tab) return;
        if (!Available) throw new InvalidOperationException("Editor surface in use.");
        Web.Visibility = Visibility.Collapsed;
        if (Web.Parent is Grid parent) parent.Children.Remove(Web);
        destination.Children.Add(Web);
        Current = tab;
    }

    private void Message(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || _failed || args.Source != _url) return;
        try
        {
            using var json = JsonDocument.Parse(args.WebMessageAsJson);
            var data = json.RootElement;
            var type = data.GetProperty("type").GetString();
            if (type == "ready") { _ready.TrySetResult(true); return; }
            if (type == "startupFailed") { Fail(); return; }
            if (data.TryGetProperty("id", out var id) && id.GetString() is { } key &&
                _tabs.TryGetValue(key, out var tab)) tab.Receive(this, type, data);
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorMessage", ex); }
    }

    internal void Post(object message)
    {
        if (_disposed || _failed || _core is null) return;
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message, MessageOptions)); }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("SFTP.EditorPost", ex);
            Fail();
        }
    }

    internal async Task<string> QueryAsync(string operation, string documentId, int seconds)
    {
        // Both arguments are local identifiers. File names and contents only
        // cross the boundary as JSON messages, never executable source.
        if (_disposed || _failed || _core is null) throw new InvalidOperationException("Monaco");
        return await _core.ExecuteScriptAsync($"remoteEditor.{operation}('{documentId}')")
            .AsTask().WaitAsync(TimeSpan.FromSeconds(seconds));
    }

    internal async Task InvokeMenuAsync(string id, long request, string action)
    {
        // ExecuteScriptAsync carries the native click's user activation. A posted message
        // loses clipboard access once the original right-click is more than a few seconds old.
        if (!Usable || _core is null) return;
        var command = JsonSerializer.Serialize(new { id, request, action });
        await _core.ExecuteScriptAsync($"remoteEditor.runMenu({command})").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal Task PasteAsync(string id, long request, string text, Func<bool> current) =>
        SendTextAsync(text, (value, _) => current()
            ? new { type = "contextMenuResult", id, request, action = "paste", text = value }
            : null);

    // Keep both the original and a split tab's draft out of the JSON header.
    // Evaluate the target on the dispatcher after copying: the user may have
    // switched tabs, closed the document or moved focus in the meantime.
    internal async Task SendTextAsync(string text, Func<string?, string?, object?> describe,
        string? draft = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Usable || _core is not { } core) return;
        var size = checked((text.Length + (draft?.Length ?? 0)) * sizeof(char));
        using var mapping = WebViewTextBuffer.TryCreate(core, size);
        if (mapping is null)
        {
            // Small messages and older WebView2 runtimes use the original wire format.
            if (describe(text, draft) is not { } message) return;
            if (size > 64 * 1024)
            {
                var json = await Task.Run(() => JsonSerializer.Serialize(message, MessageOptions), token);
                token.ThrowIfCancellationRequested();
                if (!Usable || describe(text, draft) is not { } latest) return;
                if (message.Equals(latest))
                {
                    core.PostWebMessageAsJson(json);
                    return;
                }
                // Tab visibility changed during serialization. Don't show a background model.
                message = latest;
            }
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message, MessageOptions));
            return;
        }

        var bytes = await Task.Run(() =>
        {
            var data = new byte[size];
            var encoding = System.Text.Encoding.Unicode;
            var written = encoding.GetBytes(text.AsSpan(), data);
            if (draft is not null) encoding.GetBytes(draft.AsSpan(), data.AsSpan(written));
            return data;
        }, token);
        if (!Usable) return;
        await WebViewTextBuffer.WriteAsync(mapping, bytes, size, token);
        token.ThrowIfCancellationRequested();
        if (!Usable || describe(null, null) is not { } header) return;
        var info = JsonSerializer.Serialize(new { header, draftOffset = draft is null ? -1 : text.Length }, MessageOptions);
        core.PostSharedBufferToScript(mapping, CoreWebView2SharedBufferAccess.ReadOnly, info);
    }

    internal void Release(RemoteEditorTab tab)
    {
        if (!_tabs.Remove(tab.DocumentId)) return;
        if (_tabs.Count == 0) { Dispose(); return; }
        if (Current == tab)
        {
            Current = null;
            Web.Visibility = Visibility.Collapsed;
            if (Web.Parent is Grid parent) parent.Children.Remove(Web);
        }
        Post(new { type = "dispose", id = tab.DocumentId });
    }

    internal void DisposeIfUnused()
    {
        if (_tabs.Count == 0) Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Web.LosingFocus -= WebLosingFocus;
        CloseInputMenu();
        Current = null;
        _ready.TrySetResult(false);
        var core = _core;
        _core = null;
        try
        {
            if (core is not null)
            {
                core.NavigationStarting -= NavigationStarting;
                core.ProcessFailed -= ProcessFailed;
                core.ContextMenuRequested -= InputMenuRequested;
                core.WebMessageReceived -= Message;
            }
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        try { Web.Close(); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        if (Web.Parent is Grid parent) parent.Children.Remove(Web);
    }
}

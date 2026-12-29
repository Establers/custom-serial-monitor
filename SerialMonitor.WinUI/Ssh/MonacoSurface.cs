using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    internal async Task PasteAsync(string id, long request, string text, Func<bool> current)
    {
        if (!Usable || _core is not { } core || !current() || text.Length == 0) return;
        // Posting a multi-MiB JSON string itself blocks the dispatcher, even
        // when serialization runs off-thread. Only the identifiers need JSON.
        using var mapping = WebViewTextBuffer.TryCreate(core, checked(text.Length * sizeof(char)));
        if (mapping is null)
        {
            var message = new { type = "contextMenuResult", id, request, action = "paste", text };
            var json = text.Length <= 32 * 1024
                ? JsonSerializer.Serialize(message, MessageOptions)
                : await Task.Run(() => JsonSerializer.Serialize(message, MessageOptions));
            if (Usable && current()) core.PostWebMessageAsJson(json);
            return;
        }

        var bytes = await Task.Run(() => System.Text.Encoding.Unicode.GetBytes(text));
        if (!Usable || !current()) return;
        await WebViewTextBuffer.WriteAsync(mapping, bytes, bytes.Length);
        if (!Usable || !current()) return;
        var header = JsonSerializer.Serialize(new { id, request, action = "paste" });
        core.PostSharedBufferToScript(mapping, CoreWebView2SharedBufferAccess.ReadOnly, header);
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

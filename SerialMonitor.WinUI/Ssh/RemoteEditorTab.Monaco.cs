using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    private string _documentId = "";
    private JsonElement? _viewState;
    private WeakReference<WebView2>? _modelView;
    private bool _lending, _restoring, _edited;

    private readonly string _url = EditorOrigin + "sftp-editor.html" +
        (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko" ? "?ko" : "");

    // A hidden, untouched source can be reconstructed from the original LF
    // snapshot. A saved document can still have undo history, so never move it.
    internal bool CanLendTo(RemoteEditorTab target) =>
        !_lending && Eligible(target);

    private bool Eligible(RemoteEditorTab target) =>
        target != this && Owner is not null && Owner == target.Owner && _url == target._url &&
        _core is not null && _web is not null && _ready &&
        !_closed && !_failed && !_edited && !Dirty && !Busy && !_requestingLine &&
        !HasDialog && Visibility == Visibility.Collapsed;

    private async Task<bool> TryReuseAsync()
    {
        // SetTabState may visit the new selection before hiding the old one.
        // Wait until all split panes have their final visibility.
        if (_restoring) await Task.Yield();
        if (_closed || Visibility != Visibility.Visible) return false;
        if (_host.ReusableEditor(this) is not { } previous) return false;
        previous._lending = true;
        var previousCore = previous._core!;
        var previousId = previous._documentId;
        try
        {
            // The page makes the model read-only before returning its selection,
            // folds and scroll position. It can also veto a move during IME/search.
            var raw = await previousCore.ExecuteScriptAsync("remoteEditor.park()").AsTask()
                .WaitAsync(TimeSpan.FromSeconds(1));
            if (raw == "null" || _closed || !previous.Eligible(this) ||
                previous._documentId != previousId || Visibility != Visibility.Visible)
                return false;
            var state = JsonSerializer.Deserialize<JsonElement>(raw);
            if (state.ValueKind != JsonValueKind.Object) return false;

            var web = previous._web!;
            previous.Unsubscribe(previousCore);
            previous._viewState = state;
            previous._modelView = new(web);
            previous._ready = false;
            previous._web = null;
            previous._core = null;
            previous._navigated = false;
            previous.EditorSlot.Children.Remove(web);
            _web = web;
            _core = previousCore;
            _navigated = true;
            web.Visibility = Visibility.Collapsed;
            EditorSlot.Children.Add(web);
            Subscribe(previousCore);
            return true;
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("SFTP.EditorReuse", ex);
            if (_web is not null) CloseWeb();
            return false;
        }
        finally
        {
            previous._lending = false;
            if (previous._core == previousCore && !previous._closed && previous._documentId == previousId)
                previous.Post(new { type = "resume" });
        }
    }

    // The model belongs to Monaco, not the tab currently displaying its view.
    // A split or close can take the tab away from that view. In that case
    // discard just this dormant model and keep the original SFTP snapshot.
    private bool TakeModel(WebView2? destination)
    {
        var reference = _modelView;
        _modelView = null;
        if (reference is null || !reference.TryGetTarget(out var web)) return false;
        if (web == destination) return true;
        try
        {
            if (web.Parent is not null)
                web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "dispose", id = _documentId }));
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorDispose", ex); }
        return false;
    }

    private void Subscribe(CoreWebView2 core)
    {
        core.NavigationStarting += OnNavigationStarting;
        core.ProcessFailed += Failed;
        core.WebMessageReceived += Message;
    }

    private void Unsubscribe(CoreWebView2 core)
    {
        core.NavigationStarting -= OnNavigationStarting;
        core.ProcessFailed -= Failed;
        core.WebMessageReceived -= Message;
    }

    private void CloseWeb()
    {
        // Closing alone leaves the editor reachable through WebView2 events.
        var core = _core;
        var web = _web;
        _core = null;
        _web = null;
        _navigated = false;
        try { if (core is not null) Unsubscribe(core); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        if (web is null) return;
        try { web.Close(); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorClose", ex); }
        if (web.Parent == EditorSlot) EditorSlot.Children.Remove(web);
    }
}

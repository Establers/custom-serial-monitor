using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    internal string DocumentId { get; } = Guid.NewGuid().ToString("N");
    internal MonacoSurface Surface { get; private set; }
    private bool _presenting, _hasModel, _hasEdits;
    private sealed record EditorTransfer(JsonElement? ViewState, JsonElement? Display, bool Crlf, string? Draft);
    private EditorTransfer? _parkedState;
    private long _loadId;
    private bool _loadTimedOut;

    internal bool CanConsolidate => !_presenting && CanPark;
    private bool CanPark => !_closed && !_failed && !Busy && !Dirty && !_hasEdits &&
        !_requestingLine && !HasDialog && Visibility == Visibility.Collapsed && Surface.Available;

    internal void ConsolidateInto(RemoteEditorTab target)
    {
        if (Surface != target.Surface && target.Surface.Usable && CanConsolidate)
            _ = ParkAsync(target);
    }

    // An untouched tab already owns its exact SFTP snapshot. Keep just its
    // Monaco view state and rebuild the model lazily when selected again.
    private async Task ParkAsync(RemoteEditorTab target)
    {
        _presenting = true;
        var source = Surface;
        try
        {
            await Task.Yield();
            if (!CanPark) return;
            var state = _parkedState;
            if (_hasModel)
            {
                var raw = await source.QueryAsync("transferPristine", DocumentId, 5);
                if (raw == "null") return;
                state = JsonSerializer.Deserialize<EditorTransfer>(raw, JsonSerializerOptions.Web);
                if (state is null) return;
            }
            if (!CanPark || target._closed || target._failed || Owner is null || Owner != target.Owner ||
                !_host.SameEditorPane(this, target) || source == target.Surface || !target.Surface.Usable) return;
            target.Surface.Attach(this);
            Surface = target.Surface;
            _parkedState = state;
            _hasModel = _ready = false;
            source.Release(this);
        }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("SFTP.EditorPark", ex); }
        finally
        {
            if (!_closed && Surface == source && _hasModel)
                source.Post(new { type = "resume", id = DocumentId });
            _presenting = false;
            PresentIfNeeded();
        }
    }

    public void SetTabState(bool visible, bool active)
    {
        if (!visible || !active) CloseEditMenu();
        var focus = !_active && active;
        _active = active;
        // Another editor can own the same surface while this document is parked.
        SshUi.SetTabVisibility(this, visible, Surface.Current == this ? Surface.Web : null);
        UpdateWatch();
        if (!visible || _closed || _failed) return;
        if (Surface.Current != this) PresentIfNeeded();
        else if (focus && _ready) FocusDocument();
    }

    // A save locks its model until its own finish message. If the user moves
    // the tab in the meantime, defer any split transfer until after that message.
    private void PresentIfNeeded()
    {
        if (!Showing || Surface.Current == this || _presenting || Busy) return;
        _ready = false;
        _ = PresentAsync();
    }

    private void FocusDocument()
    {
        if (Surface.Current != this) return;
        Surface.Web.Focus(FocusState.Programmatic);
        Post(new { type = "focus", id = DocumentId });
    }

    private bool Showing => !_closed && !_failed && Visibility == Visibility.Visible;

    private async Task PresentAsync()
    {
        _presenting = true;
        // The previous selection may be later in the workspace enumeration.
        // Wait for the visibility of every pane before claiming a surface.
        await Task.Yield();
        try
        {
            if (!Showing) return;
            await Surface.EnsureReadyAsync();
            if (!Showing) return;
            // A shared WebView may still be restoring the previous model.
            // Let a burst of tab selections settle behind that one request.
            // A lost acknowledgement must not hold up the next visible tab.
            if (Surface.Available && Surface.Current is { } previous && previous != this &&
                previous._presenting && previous._hasModel && !previous._loaded.Task.IsCompleted)
            {
                await Task.WhenAny(previous._loaded.Task, Task.Delay(75));
                if (!Showing) return;
            }
            if (!Surface.Available && Surface.Current != this)
            {
                try { await SplitAsync(); }
                catch (Exception ex) when (!_closed && Surface.Usable)
                {
                    // A failed destination or refused transfer doesn't mean
                    // the original renderer has failed. Keep its actual model.
                    RuntimeDiagnostics.RecordError("SFTP.EditorSplit", ex);
                    if (!Showing || Surface.Available) return;
                    if (Surface.Current is not { } neighbor || !_host.RestoreEditorPane(this, neighbor)) throw;
                    if (_notice.Length == 0)
                        ShowNotice(UiText.Get("SftpEditorSplitRestored", "Split failed. Returned to the original editor."));
                }
                return;
            }
            await ShowModelAsync(null);
        }
        catch (Exception ex)
        {
            if (_closed || (!Showing && Surface.Current != this)) return;
            RuntimeDiagnostics.RecordError("SFTP.EditorShow", ex);
            EditorFailed();
        }
        finally
        {
            _presenting = false;
            PresentIfNeeded();
        }
    }

    private async Task ShowModelAsync(EditorTransfer? transfer)
    {
        Surface.Present(this, EditorSlot);
        Theme();
        BeginLoad();
        if (_hasModel)
            Post(new { type = "show", id = DocumentId, load = _loadId, focus = _active });
        else
            await LoadTextAsync(transfer ?? _parkedState);
        await WaitForModelAsync();
    }

    private void BeginLoad()
    {
        _ready = false;
        if (_loadTimedOut)
        {
            _loadTimedOut = false;
            ShowNotice(_notice);
        }
        _loadId++;
        _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void ModelLoaded(long load)
    {
        if (_closed || _failed || load != _loadId || !_loaded.TrySetResult()) return;
        _parkedState = null;
        _hasModel = _ready = true;
        if (_loadTimedOut)
        {
            _loadTimedOut = false;
            ShowNotice(_notice);
        }
        if (Surface.Current == this)
        {
            Surface.Web.Visibility = Visibility.Visible;
            if (_active) FocusDocument();
        }
        Update();
    }

    // If the browser missed an acknowledgement, confirm the exact model in
    // place. Replaying a load would discard edits made after the original load.
    private async Task CheckLoadAsync()
    {
        var surface = Surface;
        var load = _loadId;
        try
        {
            var raw = await surface.QueryAsync("loaded", DocumentId, 3);
            if (surface == Surface && long.TryParse(raw, out var confirmed) && confirmed == load)
                ModelLoaded(load);
        }
        catch (Exception ex)
        {
            if (!_closed) RuntimeDiagnostics.RecordError("SFTP.EditorCheckLoad", ex);
        }
    }

    private async Task WaitForModelAsync(CancellationToken token = default)
    {
        var pending = _loaded.Task;
        try
        {
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3), token); return; }
            catch (TimeoutException) { await CheckLoadAsync(); }
            // The initial wait, the query and this last wait share a 20-second bound.
            await pending.WaitAsync(TimeSpan.FromSeconds(14), token);
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // Once posted, do not roll back or re-send a potentially edited model.
        if (pending.IsCompleted || pending != _loaded.Task) return;
        _loadTimedOut = true;
        ShowNotice(_notice);
        Update();
    }

    // A Monaco model cannot be moved between renderer processes. Prefer moving
    // an untouched neighbor so the edited file retains its native undo stack.
    private async Task SplitAsync()
    {
        var source = Surface;
        var destination = Owner is not null ? _host.PrepareEditor(Owner) : new MonacoSurface(_host, EditorSlot);
        try
        {
            await destination.EnsureReadyAsync();
            if (!Showing || source.Available || !destination.Available) return;
            if (_hasEdits && source.Current is { } neighbor && neighbor != this &&
                !neighbor._hasEdits && neighbor._ready && !neighbor.Busy && !neighbor._presenting)
            {
                neighbor._presenting = true;
                try
                {
                    if (await neighbor.MoveModelAsync(destination, pristineOnly: true)) return;
                }
                finally
                {
                    neighbor._presenting = false;
                    neighbor.PresentIfNeeded();
                }
            }
            if (Showing && !source.Available)
                await MoveModelAsync(destination, pristineOnly: false);
        }
        finally { destination.DisposeIfUnused(); }
    }

    private async Task<bool> MoveModelAsync(MonacoSurface destination, bool pristineOnly)
    {
        var source = Surface;
        var hadModel = _hasModel;
        var wasReady = _ready;
        var previousNotice = _notice;
        _ready = false;
        try
        {
            EditorTransfer? state = null;
            if (hadModel)
            {
                // The visible neighbor is briefly locked while taking its
                // snapshot. The page can veto this if an edit is in flight.
                var query = pristineOnly ? "transferPristine" : "transfer";
                var raw = await source.QueryAsync(query, DocumentId, 5);
                if (!Showing || source.Available || (pristineOnly && raw == "null")) return false;
                state = await Task.Run(() => JsonSerializer.Deserialize<EditorTransfer>(raw, JsonSerializerOptions.Web))
                    ?? throw new InvalidOperationException("No Monaco snapshot");
                if (!Showing || source.Available || !destination.Available) return false;
            }
            destination.Attach(this);
            Surface = destination;
            _hasModel = false;
            try
            {
                await ShowModelAsync(state);
                if (!_closed && !_ready) throw new InvalidOperationException("Monaco split failed");
            }
            catch
            {
                destination.Release(this);
                Surface = source;
                _hasModel = hadModel;
                if (_closed) source.Release(this);
                else if (source.Usable && (_failed || _loadTimedOut))
                {
                    // A failed load belongs to the destination, not the
                    // source. Restore the original tab's controls as well.
                    _failed = _loadTimedOut = false;
                    ReportError(previousNotice);
                }
                throw;
            }
            source.Release(this);
            return true;
        }
        finally
        {
            if (!_closed && Surface == source)
            {
                _ready = wasReady;
                if (pristineOnly) source.Post(new { type = "resume", id = DocumentId });
                Update();
            }
        }
    }

    private void Post(object data)
    {
        if (!_closed) Surface.Post(data);
    }

    private void Theme()
    {
        if (Surface.Current == this) Post(new { type = "theme", light = ActualTheme == ElementTheme.Light });
    }
}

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

    public void SetTabState(bool visible, bool active)
    {
        var focus = !_active && active;
        _active = active;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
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
            if (!Surface.Available && Surface.Current != this)
            {
                await SplitAsync();
                return;
            }
            await ShowModelAsync(null);
        }
        catch (Exception ex)
        {
            if (_closed || !Showing) return;
            RuntimeDiagnostics.RecordError("SFTP.EditorShow", ex);
            EditorFailed();
        }
        finally
        {
            _presenting = false;
            PresentIfNeeded();
        }
    }

    private async Task ShowModelAsync(JsonElement? transfer)
    {
        Surface.Present(this, EditorSlot);
        _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Theme();
        if (_hasModel) Post(new { type = "show", id = DocumentId, focus = _active });
        else LoadText(transfer);
        await _loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    // A Monaco model cannot be moved between renderer processes. Prefer moving
    // an untouched neighbor so the edited file retains its native undo stack.
    private async Task SplitAsync()
    {
        var source = Surface;
        var destination = new MonacoSurface(_host, EditorSlot);
        try
        {
            await destination.EnsureReadyAsync();
            if (!Showing || source.Available) return;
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
        _ready = false;
        try
        {
            JsonElement? state = null;
            if (hadModel)
            {
                // The visible neighbor is briefly locked while taking its
                // snapshot. The page can veto this if an edit is in flight.
                var query = pristineOnly ? "transferPristine" : "transfer";
                var raw = await source.QueryAsync(query, DocumentId, 5);
                if (!Showing || source.Available || (pristineOnly && raw == "null")) return false;
                state = JsonSerializer.Deserialize<JsonElement>(raw);
                if (state.Value.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("No Monaco snapshot");
            }
            destination.Attach(this);
            Surface = destination;
            _hasModel = false;
            try
            {
                await ShowModelAsync(state);
                if (!_closed && !_ready) throw new InvalidOperationException("Monaco split failed");
                source.Release(this);
                return true;
            }
            catch
            {
                destination.Release(this);
                Surface = source;
                _hasModel = hadModel;
                if (_closed) source.Release(this);
                throw;
            }
        }
        finally
        {
            if (!_closed && Surface == source)
            {
                _ready = wasReady;
                if (pristineOnly) source.Post(new { type = "resume", id = DocumentId });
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

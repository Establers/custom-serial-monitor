using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    internal bool CanEdit(RemoteEditorTab tab) => !Blocked && ReferenceEquals(_active, tab);

    internal IEnumerable<RemoteEditorTab> OtherEditors(RemoteEditorTab tab) =>
        _items.Keys.OfType<RemoteEditorTab>().Where(other => other != tab);

    private MonacoSurface? _editorPreview;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewExpiry;

    private MonacoSurface? AvailableEditor(RemoteFileBrowser owner) =>
        _items.Keys.OfType<RemoteEditorTab>()
            .FirstOrDefault(tab => tab.Owner == owner && tab.Surface.Available)?.Surface;

    // Run after visibility is final. Only coalesce within a single pane and
    // connection. Never discard another document's undo or redo history.
    private void ConsolidateEditors(List<IConnectionTab> tabs, IConnectionTab selected)
    {
        foreach (var view in tabs)
        {
            if (view is not RemoteEditorTab tab || !tab.CanConsolidate || tab.Owner is null) continue;
            if (selected is RemoteEditorTab current && current.Owner == tab.Owner)
                tab.ConsolidateInto(current);
            else
            {
                // With a non-editor selected, use a stable destination.
                foreach (var candidate in tabs)
                {
                    if (candidate is not RemoteEditorTab first || first.Owner != tab.Owner) continue;
                    tab.ConsolidateInto(first);
                    break;
                }
            }
        }
    }

    internal bool SameEditorPane(RemoteEditorTab first, RemoteEditorTab second) =>
        _workspace.Find(first) is { } pane && pane.Tabs.Contains(second);

    internal bool RestoreEditorPane(RemoteEditorTab tab, RemoteEditorTab neighbor)
    {
        if (_workspace.Find(neighbor) is not { } pane || !_items.ContainsKey(tab)) return false;
        if (pane.Tabs.Contains(tab)) return true;
        if (!_workspace.Move(tab, pane, TabDrop.Center)) return false;
        RefreshWorkspace();
        return true;
    }

    // A single short-lived blank surface per window. No SFTP traffic or file
    // data until OpenTextAsync. A timeout releases it if the file isn't opened.
    internal void PrepareEditorOnSelection(RemoteFileBrowser owner)
    {
        if (Blocked || !ReferenceEquals(_active, owner.SourceTab) || _editorPreview is not null ||
            AvailableEditor(owner) is not null) return;
        try
        {
            _editorPreview = new MonacoSurface(this, _pages);
            _previewExpiry = DispatcherQueue.CreateTimer();
            _previewExpiry.Interval = TimeSpan.FromSeconds(5);
            _previewExpiry.IsRepeating = false;
            _previewExpiry.Tick += ExpirePreview;
            _previewExpiry.Start();
        }
        catch (Exception ex)
        {
            TakePreview()?.Dispose();
            RuntimeDiagnostics.RecordError("SFTP.EditorWarmup", ex);
        }
    }

    private void ExpirePreview(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_previewExpiry == sender) TakePreview()?.Dispose();
    }

    private MonacoSurface? TakePreview()
    {
        if (_previewExpiry is not null)
        {
            _previewExpiry.Stop();
            _previewExpiry.Tick -= ExpirePreview;
            _previewExpiry = null;
        }
        var surface = _editorPreview;
        _editorPreview = null;
        return surface;
    }

    internal MonacoSurface PrepareEditor(RemoteFileBrowser owner)
    {
        var preview = TakePreview();
        var existing = AvailableEditor(owner);
        if (existing is null && preview is { Available: true }) return preview;
        preview?.Dispose();
        return existing ?? new MonacoSurface(this, _pages);
    }

    internal bool SelectOpenEditor(RemoteFileBrowser owner, string path)
    {
        if (Blocked) return true;
        var editors = _items.Keys.OfType<RemoteEditorTab>().ToArray();
        var existing = editors.FirstOrDefault(e => e.Owner == owner && e.RemotePath == path);
        if (existing is not null) { Select(existing); return true; }
        if (editors.Length < 8) return false;
        throw new IOException(UiText.Get("SftpEditorLimit", "Close an editor tab first. Up to 8 files can be open."));
    }

    internal void OpenEditor(SshTab source, RemoteFileBrowser owner, RemoteTextFile file, bool plainText,
        MonacoSurface prepared)
    {
        if (!ReferenceEquals(_active, source) || SelectOpenEditor(owner, file.Entry.Path)) return;
        var surface = prepared.Available ? prepared : PrepareEditor(owner);
        var view = new RemoteEditorTab(this, owner, file, source.Profile.DisplayAddress(), plainText, surface);
        var item = ConnectionTabItem(view);
        var name = file.Entry.Name;
        var caption = TabCaption();
        var icon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        item.Header = SshUi.WithActions(caption, icon);
        view.RefreshHeader = () =>
        {
            icon.Glyph = view.ModeGlyph;
            caption.Text = (view.Dirty ? "* " : "") + name;
            var title = (view.Dirty ? "* " : "") + view.TabLabel;
            AppToolTipService.SetToolTip(item, title);
            AutomationProperties.SetName(item, title);
            if (ReferenceEquals(_active, view)) Title = title + " - Serial Monitor";
        };
        AttachPage(view, item, static () => { }, null, null);
        Select(view);
    }

    private bool CanOpenFolder(RemoteEditorTab editor) =>
        !Blocked && !editor.Busy && _items.ContainsKey(editor) && editor.Owner is { CanReveal: true } owner &&
        _items.ContainsKey(owner.SourceTab);

    private MenuFlyoutItem EditorFolderAction(RemoteEditorTab editor)
    {
        var item = new MenuFlyoutItem
        {
            Name = "SftpReveal", Text = UiText.Get("SftpReveal", "Open containing folder"),
            IsEnabled = CanOpenFolder(editor)
        };
        item.Click += async (_, _) =>
        {
            if (!CanOpenFolder(editor) || editor.Owner is not { } owner) return;
            try
            {
                Select(owner.SourceTab);
                if (ReferenceEquals(_active, owner.SourceTab)) await owner.RevealAsync(editor.RemotePath);
            }
            catch (Exception ex) { owner.SourceTab.ReportError(ex.Message); }
        };
        return item;
    }

    internal void DetachEditors(RemoteFileBrowser owner)
    {
        TakePreview()?.Dispose();
        foreach (var editor in _items.Keys.OfType<RemoteEditorTab>().Where(e => e.Owner == owner))
            editor.Detach();
    }
}

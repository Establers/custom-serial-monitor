using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    internal bool CanEdit(RemoteEditorTab tab) => !Blocked && ReferenceEquals(_active, tab);

    internal RemoteEditorTab? ReusableEditor(RemoteEditorTab target) =>
        _items.Keys.OfType<RemoteEditorTab>().FirstOrDefault(tab => tab.CanLendTo(target));

    internal bool SelectOpenEditor(RemoteFileBrowser owner, string path)
    {
        if (Blocked) return true;
        var editors = _items.Keys.OfType<RemoteEditorTab>().ToArray();
        var existing = editors.FirstOrDefault(e => e.Owner == owner && e.RemotePath == path);
        if (existing is not null) { Select(existing); return true; }
        if (editors.Length < 8) return false;
        throw new IOException(UiText.Get("SftpEditorLimit", "Close an editor tab first. Up to 8 files can be open."));
    }

    internal void OpenEditor(SshTab source, RemoteFileBrowser owner, RemoteTextFile file, bool plainText)
    {
        if (!ReferenceEquals(_active, source) || SelectOpenEditor(owner, file.Entry.Path)) return;
        var view = new RemoteEditorTab(this, owner, file, source.Profile.DisplayAddress(), plainText);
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
        _ = view.InitializeAsync();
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
        foreach (var editor in _items.Keys.OfType<RemoteEditorTab>().Where(e => e.Owner == owner))
            editor.Detach();
    }
}

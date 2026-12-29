using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    private MenuFlyout? _editMenu;

    internal void EditorLosingFocus(DependencyObject? next)
    {
        // Opening our own flyout is expected to take focus. Any later move
        // cancels both a pending clipboard read and data already in transit.
        if (_editMenu is not null && (next is MenuFlyoutItemBase or MenuFlyoutPresenter || _editMenu.IsOpen)) return;
        _editMenu = null;
        Post(new { type = "cancelMenu", id = DocumentId });
    }

    private void CloseEditMenu()
    {
        if (Surface.Current == this) Surface.CloseInputMenu();
        var menu = _editMenu;
        _editMenu = null;
        menu?.Hide();
    }

    private void ShowEditMenu(JsonElement data)
    {
        var web = Surface.Web;
        if (!Showing || !_active || !_ready || Surface.Current != this || !web.IsLoaded) return;
        CloseEditMenu();
        var request = data.GetProperty("request").GetInt64();
        var scale = web.XamlRoot.RasterizationScale;
        var location = new Point(data.GetProperty("x").GetDouble() / scale, data.GetProperty("y").GetDouble() / scale);
        var writable = !_file.IsReadOnly && data.GetProperty("writable").GetBoolean();
        var menu = new MenuFlyout();
        if (writable)
        {
            var undo = data.GetProperty("undo").GetBoolean();
            var redo = data.GetProperty("redo").GetBoolean();
            if (undo || redo)
            {
                menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.DocumentUndo, undo));
                menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.DocumentRedo, redo));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            if (data.GetProperty("changeAll").GetString() is { Length: > 0 } label)
            {
                menu.Items.Add(new MenuFlyoutItem { Name = "changeAll", Text = label, KeyboardAcceleratorTextOverride = "Ctrl+F2" });
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.SftpCut, true));
        }
        // Monaco can copy or cut the current line even with an empty selection.
        menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.Copy, true));
        if (writable) menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.Paste, true));
        menu.Items.Add(TextContextFlyout.Item(AppShortcutAction.DocumentSelectAll, true));
        menu.Items.Add(new MenuFlyoutSeparator());
        RemoteEditorTab? other = null;
        if (writable)
        {
            menu.Items.Add(new MenuFlyoutItem { Name = "compare", Text = UiText.Get("SftpEditorCompare", "Compare with saved"),
                KeyboardAcceleratorTextOverride = "Ctrl+K D" });
            if (Owner is not null) menu.Items.Add(new MenuFlyoutItem { Name = "compareRemote", Text = CompareDeviceLabel });
            var choices = new MenuFlyoutSubItem { Text = UiText.Get("SftpCompareTab", "Compare with another saved file") };
            foreach (var candidate in _host.OtherEditors(this).Where(t => !t._file.IsReadOnly && !t._closed))
            {
                var choice = new MenuFlyoutItem { Text = candidate.TabLabel };
                choice.Click += (_, _) => other = candidate;
                choices.Items.Add(choice);
            }
            if (choices.Items.Count != 0) menu.Items.Add(choices);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        menu.Items.Add(new ToggleMenuFlyoutItem
        {
            Name = "wordWrap", Text = UiText.Get("SftpEditorWordWrap", "Word Wrap"),
            IsChecked = data.GetProperty("wordWrap").GetBoolean(),
            KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(AppShortcutAction.SftpWordWrap)[0]
        });
        menu.Items.Add(new MenuFlyoutItem
        {
            Name = "commands", Text = UiText.Get("SftpEditorCommands", "Command Palette…"),
            KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(AppShortcutAction.SftpCommandPalette)[0]
        });

        string? action = null;
        foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            item.Click += (_, _) => action = item.Name;
        bool Current() => _editMenu == menu && Showing && _active && _ready && Surface.Current == this;
        async void Closed(object? sender, object args)
        {
            menu.Closed -= Closed;
            try
            {
                if (!Current() || (action is null && other is null)) return;
                web.Focus(FocusState.Programmatic);
                if (other is not null)
                {
                    if (!other._closed && !Busy) await ShowComparisonAsync(other._file, other.TabLabel);
                    return;
                }
                if (action != "paste")
                {
                    await Surface.InvokeMenuAsync(DocumentId, request, action!);
                    return;
                }
                // WebView2 denies clipboard reads. Only fetch text on an explicit WinUI click.
                var content = Clipboard.GetContent();
                if (!content.Contains(StandardDataFormats.Text)) return;
                var text = await content.GetTextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (!Current()) return;
                if (text.Length > 16 * 1024 * 1024)
                {
                    ShowInputWarning(UiText.Get("SftpEditorPasteTooLarge", "Paste skipped. Paste smaller sections at a time."));
                    return;
                }
                await Surface.PasteAsync(DocumentId, request, text, Current);
            }
            catch (Exception ex)
            {
                RuntimeDiagnostics.RecordError("SFTP.EditorMenu", ex);
                if (Current() && action == "paste")
                    ShowInputWarning(UiText.Get("EditPasteFailed", "Paste failed. Check the clipboard."));
            }
            finally { if (_editMenu == menu) _editMenu = null; }
        }

        _editMenu = menu;
        menu.Closed += Closed;
        try { menu.ShowAt(web, location); }
        catch
        {
            menu.Closed -= Closed;
            _editMenu = null;
            throw;
        }
    }
}

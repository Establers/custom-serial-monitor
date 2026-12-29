using Microsoft.UI.Xaml.Controls;

namespace SerialMonitor.WinUI.Infrastructure;

public sealed class TextContextFlyout : MenuFlyout
{
    internal static MenuFlyoutItem Item(AppShortcutAction action, bool enabled)
    {
        var (name, label) = action switch
        {
            AppShortcutAction.DocumentUndo => ("undo", UiText.Get("EditUndo", "Undo")),
            AppShortcutAction.DocumentRedo => ("redo", UiText.Get("EditRedo", "Redo")),
            AppShortcutAction.SftpCut => ("cut", UiText.Get("SftpCut", "Cut")),
            AppShortcutAction.Copy => ("copy", UiText.Get("TerminalCopy", "Copy")),
            AppShortcutAction.Paste => ("paste", UiText.Get("TerminalPaste", "Paste")),
            AppShortcutAction.DocumentSelectAll => ("selectAll", UiText.Get("TerminalSelectAll", "Select all")),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return new MenuFlyoutItem
        {
            Name = name, Text = label, IsEnabled = enabled,
            KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(action)[0]
        };
    }

    public TextContextFlyout()
    {
        Opening += (_, _) =>
        {
            Items.Clear();
            try { Populate(); }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Text.ContextMenu", ex); }
        };
        // The application resource must not retain a closed dialog or a previous tab.
        Closed += (_, _) => Items.Clear();
    }

    private void Populate()
    {
        void Add(AppShortcutAction key, bool enabled, Action execute)
        {
            var item = Item(key, enabled);
            item.Click += (_, _) =>
            {
                try { execute(); }
                catch (Exception ex) { RuntimeDiagnostics.RecordError("Text.ContextMenu.Action", ex); }
            };
            Items.Add(item);
        }

        switch (Target)
        {
            case TextBox box:
                if (!box.IsReadOnly && (box.CanUndo || box.CanRedo))
                {
                    Add(AppShortcutAction.DocumentUndo, box.CanUndo, box.Undo);
                    Add(AppShortcutAction.DocumentRedo, box.CanRedo, box.Redo);
                    Items.Add(new MenuFlyoutSeparator());
                }
                if (!box.IsReadOnly) Add(AppShortcutAction.SftpCut, box.SelectionLength > 0, box.CutSelectionToClipboard);
                Add(AppShortcutAction.Copy, box.SelectionLength > 0, box.CopySelectionToClipboard);
                if (!box.IsReadOnly) Add(AppShortcutAction.Paste, box.CanPasteClipboardContent, box.PasteFromClipboard);
                Add(AppShortcutAction.DocumentSelectAll, box.Text.Length > 0, box.SelectAll);
                break;
            case PasswordBox password:
                Add(AppShortcutAction.Paste, password.CanPasteClipboardContent, password.PasteFromClipboard);
                Add(AppShortcutAction.DocumentSelectAll, true, password.SelectAll);
                break;
            case TextBlock text:
                Add(AppShortcutAction.Copy, text.SelectionStart.Offset != text.SelectionEnd.Offset, text.CopySelectionToClipboard);
                Add(AppShortcutAction.DocumentSelectAll, true, text.SelectAll);
                break;
            case RichTextBlock rich:
                Add(AppShortcutAction.Copy, rich.SelectionStart.Offset != rich.SelectionEnd.Offset, rich.CopySelectionToClipboard);
                Add(AppShortcutAction.DocumentSelectAll, true, rich.SelectAll);
                break;
        }
    }
}

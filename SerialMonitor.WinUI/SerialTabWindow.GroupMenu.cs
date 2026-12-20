using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using Workspace = SerialMonitor.WinUI.Infrastructure.TabWorkspace<SerialMonitor.WinUI.IConnectionTab>;

namespace SerialMonitor.WinUI;

internal sealed partial class SerialTabWindow
{
    private string ZoomLabel => _workspace.Zoomed ? UiText.Get("GroupRestore", "Restore groups") :
        UiText.Get("GroupZoom", "Maximize group");

    private static string DropLabel(TabDrop side) => side switch
    {
        TabDrop.Left => UiText.Get("GroupLeft", "Split left"),
        TabDrop.Right => UiText.Get("GroupRight", "Split right"),
        TabDrop.Top => UiText.Get("GroupTop", "Split up"),
        TabDrop.Bottom => UiText.Get("GroupBottom", "Split down"),
        _ => UiText.Get("GroupJoin", "Move to this group")
    };

    private void ToggleZoom(IConnectionTab view)
    {
        if (Blocked || !_items.ContainsKey(view)) return;
        _workspace.Select(view);
        _workspace.ToggleZoom();
        RefreshWorkspace();
    }

    private void MoveTab(IConnectionTab view, IConnectionTab destination, TabDrop side, int insert)
    {
        if (Blocked || _workspace.Find(destination) is not { } pane) return;
        if (!_workspace.Move(view, pane, side, insert)) return;
        RefreshWorkspace();
        FocusActiveTab();
    }

    private void FocusActiveTab()
    {
        if (_active is not { } active || _layout.XamlRoot is not { } root) return;
        // Preserve a TX caret or terminal selection in the moving page. Otherwise
        // route the next shortcut to the new group, never to another port's editor.
        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject;
             node is not null; node = VisualTreeHelper.GetParent(node))
            if (node == active.Page) return;
        _items[active].Focus(FocusState.Programmatic);
    }

    private void AddGroupMenu(MenuFlyout menu, IConnectionTab view)
    {
        var submenu = new MenuFlyoutSubItem { Text = UiText.Get("GroupLayout", "Split or move tabs") };
        menu.Items.Add(submenu);
        menu.Opening += (_, _) =>
        {
            submenu.Items.Clear();
            PopulateLayoutMenu(submenu.Items, view);
        };
    }

    private void PopulateLayoutMenu(IList<MenuFlyoutItemBase> items, IConnectionTab view)
    {
        if (_workspace.Find(view) is not { } source) return;
        void Option(string text, Action action, bool enabled = true)
        {
            var entry = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
            entry.Click += (_, _) =>
            {
                if (!Blocked && _items.ContainsKey(view)) action();
            };
            items.Add(entry);
        }
        if (!_workspace.Zoomed)
        {
            if (_bars.Count == Workspace.Limit)
                Option(UiText.Get("GroupLimit", "Maximum of four groups"), () => { }, false);
            else if (source.Tabs.Count == 1)
                Option(UiText.Get("GroupNeedTab", "Add a tab to split this group"), () => { }, false);
            else
            {
                foreach (var side in new[] { TabDrop.Right, TabDrop.Bottom, TabDrop.Left, TabDrop.Top })
                    Option(DropLabel(side), () => MoveTab(view, view, side, -1));
            }

            var index = 0;
            foreach (var destination in _workspace.Panes)
            {
                index++;
                if (destination == source) continue;
                var target = destination.Selected;
                Option(UiText.Format("GroupMove", "Move to group {0} · {1}", index, target.TabLabel),
                    () => MoveTab(view, target, TabDrop.Center, -1));
            }
        }
        if (_bars.Count > 1)
        {
            Option(ZoomLabel, () => ToggleZoom(view));
            if (SplitMode && view is MainWindow)
                Option(_toolsOpen ? UiText.Get("GroupHideTools", "Hide tools") : UiText.Get("GroupTools", "Show tools"),
                    () => { Select(view); ToggleTools(); });
            Option(UiText.Get("GroupMerge", "Join all groups"), () =>
            {
                _workspace.Select(view);
                _workspace.Merge();
                RefreshWorkspace();
                FocusActiveTab();
            });
        }
        if (_workspace.CanUndo) Option(UiText.Get("GroupUndo", "Undo layout change"), () =>
        {
            _workspace.Undo();
            RefreshWorkspace();
            FocusActiveTab();
        });
    }
}

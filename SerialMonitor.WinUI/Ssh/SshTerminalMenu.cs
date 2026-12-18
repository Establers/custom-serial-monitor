using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// WebView2 owns the commands, including the paste event consumed by ssh.js.
// Keep a request alive only while its WinUI menu belongs to this session.
internal sealed class SshTerminalMenu
{
    private Action? _cancel;

    internal void Cancel() => _cancel?.Invoke();

    internal void Show(WebView2 view, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        Cancel();
        try
        {
            var menu = new MenuFlyout();
            int? selected = null;
            Populate(menu.Items, args.MenuItems, id => selected = id);
            if (menu.Items.Count == 0) return;

            var scale = view.XamlRoot.RasterizationScale;
            var location = new Point(args.Location.X / scale, args.Location.Y / scale);
            var deferral = args.GetDeferral();
            void Closed(object? sender, object e) => Finish(cancel: false);
            void Finish(bool cancel)
            {
                _cancel = null;
                menu.Closed -= Closed;
                try
                {
                    try
                    {
                        if (cancel) menu.Hide();
                        else if (selected is int id) args.SelectedCommandId = id;
                    }
                    finally { deferral.Complete(); }
                }
                catch (Exception ex)
                {
                    // The renderer may already be gone when the tab is retired.
                    RuntimeDiagnostics.RecordError("SSH.ContextMenu.Close", ex);
                }
            }

            _cancel = () => Finish(cancel: true);
            menu.Closed += Closed;
            menu.ShowAt(view, location);
            args.Handled = true;
        }
        catch (Exception ex)
        {
            // Leave the browser's own menu available if the presenter cannot open.
            Cancel();
            RuntimeDiagnostics.RecordError("SSH.ContextMenu", ex);
        }
    }

    private static void Populate(IList<MenuFlyoutItemBase> items, IEnumerable<CoreWebView2ContextMenuItem> source,
        Action<int> select)
    {
        var separate = false;
        foreach (var command in source)
        {
            // WebView2 includes Print in the event even when its own menu hides it.
            if (command.Name == "print") continue;
            if (command.Kind == CoreWebView2ContextMenuItemKind.Separator)
            {
                separate = items.Count > 0;
                continue;
            }
            if (separate) items.Add(new MenuFlyoutSeparator());
            separate = false;

            // Browser labels contain mnemonic markers such as "&Copy" and "복사(&C)".
            var label = Regex.Replace(command.Label, @"\s*\(&[A-Za-z]\)$|&(?!&)", "");
            if (command.Kind == CoreWebView2ContextMenuItemKind.Submenu)
            {
                var sub = new MenuFlyoutSubItem { Text = label, IsEnabled = command.IsEnabled };
                Populate(sub.Items, command.Children, select);
                items.Add(sub);
                continue;
            }

            MenuFlyoutItem item = command.Kind switch
            {
                CoreWebView2ContextMenuItemKind.CheckBox => new ToggleMenuFlyoutItem { IsChecked = command.IsChecked },
                CoreWebView2ContextMenuItemKind.Radio => new RadioMenuFlyoutItem { IsChecked = command.IsChecked },
                _ => new MenuFlyoutItem()
            };
            item.Text = label;
            item.IsEnabled = command.IsEnabled;
            item.KeyboardAcceleratorTextOverride = command.ShortcutKeyDescription;
            var id = command.CommandId;
            item.Click += (_, _) => select(id);
            items.Add(item);
        }
    }
}

using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// Keep the browser's command IDs for real HTML inputs and xterm's hidden textarea.
// The editor body is a Monaco model, with its own commands and selection instead.
internal sealed class WebViewEditMenu
{
    private Action? _cancel;

    internal void Cancel() => _cancel?.Invoke();

    internal void Show(WebView2 view, CoreWebView2ContextMenuRequestedEventArgs args, Action<string>? terminal = null)
    {
        args.Handled = true;
        Cancel();
        try
        {
            var menu = new MenuFlyout();
            int? selected = null;
            void BrowserCommand(AppShortcutAction action)
            {
                var item = TextContextFlyout.Item(action, false);
                var command = args.MenuItems.FirstOrDefault(entry => entry.Name == item.Name);
                if (command is not null)
                {
                    item.IsEnabled = command.IsEnabled;
                    var id = command.CommandId;
                    item.Click += (_, _) => selected = id;
                }
                menu.Items.Add(item);
            }
            if (terminal is null)
            {
                if (args.MenuItems.Any(entry => entry.Name is "undo" or "redo" && entry.IsEnabled))
                {
                    BrowserCommand(AppShortcutAction.DocumentUndo);
                    BrowserCommand(AppShortcutAction.DocumentRedo);
                    menu.Items.Add(new MenuFlyoutSeparator());
                }
                BrowserCommand(AppShortcutAction.SftpCut);
            }
            BrowserCommand(AppShortcutAction.Copy);
            BrowserCommand(AppShortcutAction.Paste);
            string? localAction = null;
            if (terminal is null) BrowserCommand(AppShortcutAction.DocumentSelectAll);
            else
            {
                // The browser's Select All only sees xterm's hidden textarea. Ctrl+A belongs to the shell.
                var all = new MenuFlyoutItem { Name = "selectAll", Text = UiText.Get("TerminalSelectAll", "Select all") };
                all.Click += (_, _) => localAction = "selectAll";
                menu.Items.Add(all);
                var clear = new MenuFlyoutItem { Name = "clearScreen", Text = UiText.Get("SshClearScreen", "Clear screen") };
                clear.Click += (_, _) => localAction = "clearScreen";
                menu.Items.Add(clear);
            }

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
                    if (!cancel && localAction is not null) terminal?.Invoke(localAction);
                }
                catch (Exception ex)
                {
                    // The renderer may already be gone when the tab is retired.
                    RuntimeDiagnostics.RecordError("WebView.ContextMenu.Close", ex);
                }
            }

            _cancel = () => Finish(cancel: true);
            menu.Closed += Closed;
            menu.ShowAt(view, location);
        }
        catch (Exception ex)
        {
            Cancel();
            RuntimeDiagnostics.RecordError("WebView.ContextMenu", ex);
        }
    }
}

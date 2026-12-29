using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

// WebView2 owns clipboard access, including the paste event consumed by ssh.js.
// Keep a request alive only while its WinUI menu belongs to this session.
internal sealed class SshTerminalMenu
{
    private Action? _cancel;

    internal void Cancel() => _cancel?.Invoke();

    internal void Show(WebView2 view, CoreWebView2ContextMenuRequestedEventArgs args, Action<string> invoke)
    {
        args.Handled = true;
        Cancel();
        try
        {
            var menu = new MenuFlyout();
            int? selected = null;
            void ClipboardCommand(string name, string label, AppShortcutAction action)
            {
                var command = args.MenuItems.FirstOrDefault(item => item.Name == name);
                var item = new MenuFlyoutItem
                {
                    Name = name, Text = label, IsEnabled = command?.IsEnabled == true,
                    KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(action)[0]
                };
                if (command is not null)
                {
                    var id = command.CommandId;
                    item.Click += (_, _) => selected = id;
                }
                menu.Items.Add(item);
            }
            ClipboardCommand("copy", UiText.Get("TerminalCopy", "Copy"), AppShortcutAction.Copy);
            ClipboardCommand("paste", UiText.Get("TerminalPaste", "Paste"), AppShortcutAction.Paste);

            // The browser's Select All only sees xterm's hidden textarea. Ctrl+A belongs to the shell.
            var all = new MenuFlyoutItem { Name = "selectAll", Text = UiText.Get("TerminalSelectAll", "Select all") };
            string? localAction = null;
            all.Click += (_, _) => localAction = "selectAll";
            menu.Items.Add(all);
            var clear = new MenuFlyoutItem { Name = "clearScreen", Text = UiText.Get("SshClearScreen", "Clear screen") };
            clear.Click += (_, _) => localAction = "clearScreen";
            menu.Items.Add(clear);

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
                    if (!cancel && localAction is not null) invoke(localAction);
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
        }
        catch (Exception ex)
        {
            Cancel();
            RuntimeDiagnostics.RecordError("SSH.ContextMenu", ex);
        }
    }
}

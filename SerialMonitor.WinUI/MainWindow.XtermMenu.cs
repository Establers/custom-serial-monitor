using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Foundation;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private MenuFlyout? _logMenu;

    private void ShowLogMenu(JsonElement request)
    {
        var view = XtermLogWebView;
        if (!_isXtermReady || !view.IsLoaded) return;
        var id = request.GetProperty("id").GetInt64();
        var selection = request.GetProperty("hasSelection").GetBoolean();
        var scale = view.XamlRoot.RasterizationScale;
        var location = new Point(request.GetProperty("x").GetDouble() / scale, request.GetProperty("y").GetDouble() / scale);
        var menu = new MenuFlyout();
        string? action = null;

        void Add(string name, string label, bool enabled = true, AppShortcutAction? shortcut = null)
        {
            var item = new MenuFlyoutItem { Name = name, Text = label, IsEnabled = enabled };
            if (shortcut is { } key) item.KeyboardAcceleratorTextOverride = AppShortcuts.Catalog.Gestures(key)[0];
            item.Click += (_, _) => action = name;
            menu.Items.Add(item);
        }
        Add("copy", UiText.Get("TerminalCopy", "Copy"), selection, AppShortcutAction.Copy);
        Add("copyAllVisible", UiText.Get("LogCopyVisible", "Copy all visible"));
        Add("copySinceLastTx", UiText.Get("LogCopyFromTx", "Copy since last TX"));
        Add("copySinceLastMark", UiText.Get("LogCopyFromMark", "Copy since last MARK"));
        menu.Items.Add(new MenuFlyoutSeparator());
        var follow = new ToggleMenuFlyoutItem
        {
            Name = "toggleAutoScroll", Text = UiText.Get("LogAutoScroll", "Auto scroll"),
            IsChecked = _viewModel.IsAutoScrollEnabled
        };
        follow.Click += (_, _) => action = follow.Name;
        menu.Items.Add(follow);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("clear", UiText.Get("LogMenuClear", "Clear screen"));
        Add("quickMarker", UiText.Get("LogMenuMarker", "Quick marker"), shortcut: AppShortcutAction.Marker);
        Add("searchSelected", UiText.Get("LogSearchSelected", "Search selected text"), selection);

        // Release the selection snapshot on dismissal too. Only Copy and Search send text back.
        void Closed(object? sender, object e)
        {
            menu.Closed -= Closed;
            if (_logMenu != menu) return;
            _logMenu = null;
            if (IsClosingOrClosed) return;
            try
            {
                view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "contextMenuResult", id, action = _backgroundTab ? null : action
                }));
            }
            catch (Exception ex) { RuntimeDiagnostics.RecordError("Log.ContextMenu.Close", ex); }
        }

        _logMenu?.Hide();
        _logMenu = menu;
        menu.Closed += Closed;
        try { menu.ShowAt(view, location); }
        catch
        {
            Closed(null, EventArgs.Empty);
            throw;
        }
    }
}

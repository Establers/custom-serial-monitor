using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal sealed partial class LocalTerminalTab
{
    private StackPanel NewTerminalTools()
    {
        var add = SshTool.Create("TerminalNew", "M8 2 V14 M2 8 H14", UiText.Get("TerminalNew", "New terminal"));
        var choose = SshTool.Create("TerminalChoose", "M3 6 L8 11 13 6", UiText.Get("TerminalChoose", "Select shell for a new terminal"));
        var menu = new MenuFlyout();
        choose.Flyout = menu;
        add.Click += (_, _) =>
        {
            if (_host.Shells.Default is { } shell) _host.OpenTerminal(this, shell);
        };
        add.PointerEntered += (_, _) => SshUi.LabelIcon(add,
            $"{UiText.Get("TerminalNew", "New terminal")} · {_host.Shells.Default?.Name}");
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var defaults = new MenuFlyoutSubItem
            {
                Name = "TerminalDefaults", Text = UiText.Get("TerminalDefaults", "Select default shell")
            };
            foreach (var shell in _host.Shells.Items)
            {
                var item = new MenuFlyoutItem { Text = shell.Name, Name = "TerminalNew" + shell.Kind };
                AppToolTipService.SetToolTip(item, shell.Executable);
                item.Click += (_, _) => _host.OpenTerminal(this, shell);
                menu.Items.Add(item);
                var select = new MenuFlyoutItem { Text = shell.Name, Name = "TerminalDefault" + shell.Kind };
                if (shell == _host.Shells.Default)
                {
                    item.Text += " · " + UiText.Get("TerminalDefault", "Default");
                    select.Icon = new SymbolIcon(Symbol.Accept);
                }
                AppToolTipService.SetToolTip(select, shell.Executable);
                select.Click += async (_, _) => await SetDefaultShellAsync(shell);
                defaults.Items.Add(select);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(defaults);
        };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { add, choose } };
    }

    private async Task SetDefaultShellAsync(LocalShell shell)
    {
        if (_closed || !_terminal.Active) return;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _host.Shells.SetDefaultAsync(shell, deadline.Token).WaitAsync(deadline.Token);
            if (!_closed && _terminal.Active) _terminal.FocusConsole();
        }
        catch (OperationCanceledException) { ReportError(UiText.Get("TerminalTimeout", "The operation timed out. Try again.")); }
        catch (Exception ex) { ReportError(ex.Message); }
    }
}

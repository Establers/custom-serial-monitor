using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class RemoteEditorTab
{
    private bool _requestingLine;
    private static string JumpTitle => UiText.Get("SftpGoToLine", "Go to line");
    internal static string JumpLabel => JumpTitle + "  " + AppShortcuts.Catalog.Gestures(AppShortcutAction.GoTo)[0];

    private async Task GoToLineAsync()
    {
        if (_requestingLine || _closed || !_active || !_ready || Busy || HasDialog) return;
        _requestingLine = true;
        var file = _file;
        try
        {
            int current, count;
            if (_plain is not null)
                (current, count) = (_plain.CurrentLineNumber, _plain.LineCount);
            else
            {
                var json = await _core!.ExecuteScriptAsync("remoteEditor.lines()").AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                if (JsonSerializer.Deserialize<int[]>(json) is not [var line, var lines]) return;
                (current, count) = (line, lines);
            }
            if (_closed || !_active || !_ready || Busy || _file != file || HasDialog) return;
            var input = SshUi.Input("SftpLineNumber", current.ToString(CultureInfo.InvariantCulture), 9);
            var title = file.PageCount > 1 ? UiText.Get("SftpGoToSectionLine", "Go to line in this section") : JumpTitle;
            var dialog = SshUi.Dialog(this, title, CompactForm.Row($"1 – {count:N0}", input),
                UiText.Get("SftpGo", "Go"));
            dialog.DefaultButton = ContentDialogButton.Primary;
            int number = current;
            input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
                int.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 1 && number <= count;
            dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
            var result = await ShowDialogAsync(dialog);
            if (_closed || !_active || !_ready || Busy || _file != file) return;
            if (result == ContentDialogResult.Primary && number >= 1 && number <= count)
            {
                if (_plain is not null) _plain.GoToLine(number);
                else Post(new { type = "goToLine", line = number });
            }
            if (_plain is not null) _plain.FocusDocument();
            else { _web?.Focus(FocusState.Programmatic); Post(new { type = "focus" }); }
        }
        catch (Exception ex) { if (!_closed) ReportError(ex.Message); }
        finally { _requestingLine = false; }
    }
}

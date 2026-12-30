using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private ContentDialog? _quickVariablesDialog;

    private Task ShowQuickCommandErrorAsync(string message) =>
        ShowWindowDialogAsync(new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("QuickVariableTitle", "Send quick command"),
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = UiText.Get("SequenceTipsClose", "Close")
        });

    private void CancelQuickVariables()
    {
        var dialog = _quickVariablesDialog;
        _quickVariablesDialog = null;
        try { dialog?.Hide(); }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("QuickCommand.Close", ex); }
    }

    private async Task<string[]?> ShowQuickVariablesAsync(QuickCommandPrompt request)
    {
        if (IsClosingOrClosed || _backgroundTab || _dialogGate?.IsActive == true || _quickVariablesDialog != null)
            return null;

        var template = request.Template;
        var hex = template.Mode == TxSendMode.Hex;
        var mode = hex ? "HEX" : request.Ending == TxLineEndingMode.None ? "TXT"
            : "TXT · " + request.Ending.ToString().ToUpperInvariant();
        var inputs = new TextBox[template.Names.Length];
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{request.Port}  ·  {mode}  ·  {request.Name}",
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var hint = hex ? UiText.Get("QuickVariableHexHint", "HEX bytes, e.g. 01 FF")
                       : UiText.Get("QuickVariableTextHint", "Enter value");
        for (var i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i] = CreateDialogTextBox("", hint);
            // Keep an overflow character so a long paste can never silently send its prefix.
            input.MaxLength = QuickCommandTemplate.MaxValueLength + 1;
            input.IsSpellCheckEnabled = input.IsTextPredictionEnabled = false;
            var label = new TextBlock { Text = template.Names[i], TextTrimming = TextTrimming.CharacterEllipsis };
            AppToolTipService.SetToolTip(label, template.Names[i]);
            panel.Children.Add(CompactForm.Row(label, input));
        }

        var header = new TextBlock { Opacity = .8, FontSize = 12 };
        var title = UiText.Get("QuickVariablePreview", "Send preview");
        var preview = CreateDialogTextBox("", "");
        preview.IsReadOnly = true;
        preview.FontFamily = new FontFamily("Consolas");
        var error = new TextBlock { Style = (Style)Application.Current.Resources["CompactDialogErrorTextStyle"] };
        panel.Children.Add(header);
        panel.Children.Add(preview);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = UiText.Get("QuickVariableTitle", "Send quick command"),
            Content = new ScrollViewer
            {
                Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false
            },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            PrimaryButtonText = UiText.Get("QuickVariableSend", "Send"),
            IsPrimaryButtonEnabled = false,
            CloseButtonText = UiText.Get("DialogCancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        dialog.Resources["ContentDialogMaxWidth"] = 448d;
        var queued = false;
        string[]? previewed = null;
        string[]? confirmed = null;

        void Refresh()
        {
            var values = Array.ConvertAll(inputs, input => input.Text);
            if (template.TryExpand(values, out var text, out var reason))
            {
                var bytes = TxPayloadEncoder.Encode(text, template.Mode, request.Ending);
                preview.Text = hex ? HexFormatter.Format(bytes) :
                    text.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
                header.Text = title + " · " + UiText.Format("QuickVariableByteCount", "{0:N0} bytes", bytes.Length);
                error.Visibility = Visibility.Collapsed;
                previewed = values;
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }
            dialog.IsPrimaryButtonEnabled = false;
            header.Text = title;
            preview.Text = "";
            error.Text = QuickVariableText.Error(reason);
            error.Visibility = reason == VariableError.Missing ? Visibility.Collapsed : Visibility.Visible;
        }

        void Changed(TextBox sender, TextBoxTextChangingEventArgs args)
        {
            if (_quickVariablesDialog != dialog) return;
            // Invalidate synchronously. Neither a click nor Enter may confirm
            // a different value while the next UI update is still pending.
            previewed = null;
            dialog.IsPrimaryButtonEnabled = false;
            if (queued) return;
            queued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                queued = false;
                if (_quickVariablesDialog != dialog) return;
                try { Refresh(); }
                catch (Exception ex)
                {
                    RuntimeDiagnostics.RecordError("QuickCommand.Preview", ex);
                    CancelQuickVariables();
                }
            });
        }

        void Confirm(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            args.Cancel = true;
            if (_quickVariablesDialog != dialog || previewed is null || queued) return;
            for (var i = 0; i < inputs.Length; i++)
                if (inputs[i].Text != previewed[i]) return;
            confirmed = previewed;
            args.Cancel = false;
        }

        _quickVariablesDialog = dialog;
        try
        {
            header.Text = title;
            foreach (var input in inputs) input.TextChanging += Changed;
            dialog.PrimaryButtonClick += Confirm;
            var result = await ShowWindowDialogAsync(dialog);
            return result == ContentDialogResult.Primary && _quickVariablesDialog == dialog &&
                !IsClosingOrClosed && !_backgroundTab ? confirmed : null;
        }
        finally
        {
            if (_quickVariablesDialog == dialog) _quickVariablesDialog = null;
            dialog.PrimaryButtonClick -= Confirm;
            foreach (var input in inputs) input.TextChanging -= Changed;
        }
    }
}

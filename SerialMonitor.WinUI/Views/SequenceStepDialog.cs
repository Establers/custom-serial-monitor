using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.Core.Sequences;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Views;

internal sealed class SequenceStepDialog : ContentDialog
{
    public CommandSequenceStep? Result { get; private set; }

    public SequenceStepDialog(CommandSequenceStep source, TxSendMode inheritedMode, TxSendMode? defaultTxMode = null)
    {
        Style = (Style)Application.Current.Resources["CompactContentDialogStyle"];
        var fieldStyle = (Style)Application.Current.Resources["DialogFieldTextBoxStyle"];
        var edit = new SequenceStepEditSession(source);
        source = edit.Draft;
        Title = UiText.Get("StepFieldTitle", "Sequence step");
        // Use the same dialog width for both kinds, independent of hint length.
        Resources["ContentDialogMinWidth"] = 440d;
        Resources["ContentDialogMaxWidth"] = 440d;
        Resources["TextBoxTopHeaderMargin"] = Resources["ComboBoxTopHeaderMargin"] = new Thickness(0, 0, 0, 4);
        PrimaryButtonText = UiText.Get("DialogSave", "Save"); CloseButtonText = UiText.Get("DialogCancel", "Cancel");
        DefaultButton = ContentDialogButton.Primary;
        var kind = new ComboBox { Header = UiText.Get("StepFieldKind", "Step type"), ItemsSource = new[] { "TX", UiText.Get("StepCheckKind", "RX Check") },
            SelectedIndex = source.Kind == CommandSequenceStepKind.RxCheck ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var command = new TextBox { Style = fieldStyle, Header = UiText.Get("StepFieldContent", "Content"), FontFamily = new FontFamily("Consolas"),
            AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap,
            Text = SingleLineCommandText.ForEditing(source.CommandText) };
        var lineBreakHint = new TextBlock { Text = UiText.Get("StepFieldLineBreaks", "Line breaks are shown as spaces. Review the command before saving."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .75,
            Visibility = SingleLineCommandText.HasLineBreaks(source.CommandText) ? Visibility.Visible : Visibility.Collapsed };
        var mode = new ComboBox { Header = UiText.Get("StepFieldMode", "TX mode"), ItemsSource = new[] { "Global", "Terminal", "Hex" },
            SelectedIndex = source.TxMode switch { TxSendMode.Terminal => 1, TxSendMode.Hex => 2, _ => 0 },
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var ending = new ComboBox { Header = UiText.Get("StepFieldEnding", "Line ending"), ItemsSource = new[] { "Global", "None", "CR", "LF", "CRLF" },
            SelectedIndex = source.LineEndingMode switch { TxLineEndingMode.None => 1, TxLineEndingMode.Cr => 2,
                TxLineEndingMode.Lf => 3, TxLineEndingMode.Crlf => 4, _ => 0 }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var txSettings = new Grid { ColumnSpacing = 8 };
        txSettings.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        txSettings.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        txSettings.Children.Add(mode); Grid.SetColumn(ending, 1); txSettings.Children.Add(ending);
        var duration = new TextBox { Style = fieldStyle, Text = source.DelayAfterMs.ToString(CultureInfo.InvariantCulture),
            PlaceholderText = $"0 ~ {SequenceRunStep.MaxDelayMs}", HorizontalAlignment = HorizontalAlignment.Stretch };
        var waitMode = new ComboBox { Header = UiText.Get("StepFieldWait", "Wait mode"), ItemsSource = new[] { UiText.Get("StepFieldFullWindow", "Wait for full duration"), UiText.Get("StepFieldUntilMatch", "Wait after a match") },
            SelectedIndex = source.DelayAfterMatchMs.HasValue ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var afterMatch = new TextBox { Style = fieldStyle, Header = UiText.Get("StepFieldAfterMatch", "After match (ms)"), PlaceholderText = duration.PlaceholderText,
            Text = (source.DelayAfterMatchMs ?? 0).ToString(CultureInfo.InvariantCulture) };
        var rxSettings = new Grid { ColumnSpacing = 8 };
        rxSettings.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
        rxSettings.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
        rxSettings.Children.Add(waitMode); Grid.SetColumn(afterMatch, 1); rxSettings.Children.Add(afterMatch);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .75, FontSize = 12 };
        var format = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var followTxMode = new HyperlinkButton { Content = UiText.Get("StepFieldFollow", "Use sequence TX mode"), Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left };
        var name = new TextBox { Style = fieldStyle, Header = UiText.Get("StepFieldName", "Name (optional)"), Text = source.Name ?? "" };
        var comment = new TextBox { Style = fieldStyle, Header = UiText.Get("StepFieldNote", "Notes (optional)"), Text = source.Comment ?? "" };
        var error = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 12 };
        var panel = new StackPanel { Spacing = 6, MinWidth = 340 };
        foreach (var item in new UIElement[] { kind, command, lineBreakHint, format, followTxMode, txSettings, duration, rxSettings, hint, name, comment, error }) panel.Children.Add(item);
        Content = new ScrollViewer { Content = panel, MaxHeight = 590, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        TxSendMode? SelectedMode() => mode.SelectedIndex switch { 1 => TxSendMode.Terminal, 2 => TxSendMode.Hex, _ => null };
        void Update()
        {
            var rx = kind.SelectedIndex == 1;
            var effectiveMode = rx ? source.TxMode ?? inheritedMode : SelectedMode() ?? defaultTxMode ?? inheritedMode;
            command.Header = rx ? UiText.Get("StepFieldExpected", "Expected RX pattern") : UiText.Get("StepFieldPayload", "Command to send");
            command.PlaceholderText = effectiveMode == TxSendMode.Hex ? (rx ? "AA 55 ?? 00" : "AA 10 01") : (rx ? "READY" : "status");
            txSettings.Visibility = rx ? Visibility.Collapsed : Visibility.Visible;
            ending.IsEnabled = effectiveMode != TxSendMode.Hex;
            var modeName = effectiveMode == TxSendMode.Hex ? "HEX" : "Terminal";
            format.Text = rx ? source.TxMode.HasValue ? UiText.Format("StepStoredMode", "{0} · saved for this step", modeName)
                : UiText.Format("StepInheritedMode", "{0} · using sequence TX mode", modeName) : UiText.Get("StepFieldGlobalHint", "Global uses the main TX settings when the sequence starts.");
            followTxMode.Visibility = rx && source.TxMode.HasValue ? Visibility.Visible : Visibility.Collapsed;
            rxSettings.Visibility = rx ? Visibility.Visible : Visibility.Collapsed;
            var early = waitMode.SelectedIndex == 1;
            afterMatch.Visibility = early ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(waitMode, early ? 1 : 2);
            duration.Header = rx ? UiText.Get("StepFieldDuration", "RX check (ms, up to 2 hours)") : UiText.Get("StepFieldDelay", "Wait after TX (ms, up to 2 hours)");
            hint.Text = rx ? (early
                ? UiText.Get("StepFieldMatchHint", "After a match, wait the specified time. Zero continues immediately. Otherwise continue when the check expires.")
                : UiText.Get("StepFieldWindowHint", "Wait for the entire check even if a match arrives early."))
                + "\n" + (effectiveMode == TxSendMode.Hex
                    ? UiText.Get("StepHexHint", "Includes RX since the last TX. Use ?? to skip one byte.")
                    : UiText.Get("StepTextHint", "Includes RX since the last TX. Matching is case-sensitive."))
                : UiText.Get("StepFieldTxHint", "Wait for the specified time after sending, then continue.");
        }
        kind.SelectionChanged += (_, _) => Update(); mode.SelectionChanged += (_, _) => Update();
        waitMode.SelectionChanged += (_, _) => Update(); Update();
        followTxMode.Click += (_, _) => { edit.FollowTxMode(); Update(); };
        void ShowError(string message)
        {
            error.Text = message;
            error.Visibility = Visibility.Visible;
            error.StartBringIntoView();
        }
        command.BeforeTextChanging += (sender, args) =>
        {
            if (!SingleLineCommandText.HasLineBreaks(args.NewText)) return;
            args.Cancel = true;
            ShowError(UiText.Get("StepFieldNoBreaks", "Enter a single line for the TX command or RX pattern."));
        };
        PrimaryButtonClick += (dialog, args) =>
        {
            try
            {
                var rx = kind.SelectedIndex == 1;
                var selectedMode = rx ? source.TxMode : SelectedMode();
                if (SingleLineCommandText.HasLineBreaks(command.Text))
                    throw new ArgumentException(UiText.Get("StepFieldNoBreaks", "Enter a single line for the TX command or RX pattern."));
                if (command.Text.Length == 0 || (!rx && selectedMode is null && string.IsNullOrWhiteSpace(command.Text)))
                    throw new ArgumentException(rx ? UiText.Get("StepFieldNeedRx", "Enter the expected RX pattern.") : UiText.Get("StepFieldNeedTx", "Enter a command to send."));
                var ms = ParseDuration(duration);
                int? delayAfterMatch = rx && waitMode.SelectedIndex == 1 ? ParseDuration(afterMatch) : null;
                if (rx) new ResponseCheck((selectedMode ?? inheritedMode) == TxSendMode.Hex ? "hex" : "text", command.Text).Validate();
                else if ((selectedMode ?? defaultTxMode ?? inheritedMode) == TxSendMode.Hex && !HexPayloadParser.TryParse(command.Text, out _, out var message))
                    throw new ArgumentException(message);
                Result = edit.CreateResult();
                Result.Kind = rx ? CommandSequenceStepKind.RxCheck : CommandSequenceStepKind.Tx;
                Result.CommandText = command.Text; Result.TxMode = selectedMode;
                Result.DelayAfterMatchMs = delayAfterMatch;
                Result.DelayAfterMs = ms; Result.Name = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text.Trim();
                Result.Comment = string.IsNullOrWhiteSpace(comment.Text) ? null : comment.Text.Trim();
                Result.LineEndingMode = rx ? TxLineEndingMode.None : ending.SelectedIndex switch
                { 1 => TxLineEndingMode.None, 2 => TxLineEndingMode.Cr, 3 => TxLineEndingMode.Lf, 4 => TxLineEndingMode.Crlf, _ => null };
            }
            catch (ArgumentException ex) { args.Cancel = true; ShowError(ex.Message); }
        };
    }

    private static int ParseDuration(TextBox field)
    {
        if (!int.TryParse(field.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) ||
            ms is < 0 or > SequenceRunStep.MaxDelayMs)
            throw new ArgumentException(UiText.Format("StepTimeRange", "{0} · Enter a whole number from 0 to {1:N0}.", field.Header, SequenceRunStep.MaxDelayMs));
        return ms;
    }
}

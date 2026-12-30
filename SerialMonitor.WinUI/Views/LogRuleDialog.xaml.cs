using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Views;

public sealed partial class LogRuleDialog : ContentDialog
{
    private readonly RuleColorPalette _foreground;
    private readonly RuleColorPalette _background;

    public LogRuleDialog(LogRule source, IEnumerable<string> colors, IEnumerable<CommandSequence> sequences)
    {
        InitializeComponent();
        NameBox.Text = source.Name;
        KeywordBox.Text = source.Keyword;
        EnabledBox.IsChecked = source.Enabled;
        CaseBox.IsChecked = source.CaseSensitive;
        RegexBox.IsChecked = source.UseRegex;
        EventBox.IsChecked = source.UseForEvent;
        HighlightBox.IsChecked = source.UseForHighlight;
        FilterBox.IsChecked = source.UseAsViewFilter;
        ModeBox.SelectedIndex = source.Mode == LogRuleMatchMode.Hex ? 1 : 0;
        DirectionBox.ItemsSource = Enum.GetValues<HighlightMatchDirection>();
        DirectionBox.SelectedItem = source.MatchDirection;
        var palette = colors.ToArray();
        _foreground = new RuleColorPalette(ForegroundBox, palette, false, source.ForegroundColor);
        _background = new RuleColorPalette(BackgroundBox, palette, true, source.BackgroundColor);
        _foreground.Picked += _ => UpdatePreview();
        _background.Picked += _ => UpdatePreview();
        ActualThemeChanged += (_, _) => UpdatePreview();
        UpdatePreview();
        PriorityBox.Text = source.Priority.ToString(CultureInfo.InvariantCulture);
        CooldownBox.Text = RuleNotificationLimits.ClampCooldown(source.NotificationCooldownSeconds)
            .ToString(CultureInfo.InvariantCulture);
        TrayBox.IsChecked = source.TrayNotificationEnabled;
        SoundBox.IsChecked = source.SoundNotificationEnabled;
        PopupBox.IsChecked = source.PopupNotificationEnabled;
        SetOptions(TriggerSequenceBox,
            new[] { "(none)" }.Concat(sequences.Where(sequence =>
                CommandSequenceTriggerPolicy.CanUseAsTrigger(sequence) ||
                (sequence.Steps.Count > 0 && string.Equals(sequence.Name, source.TriggerSequenceName, StringComparison.OrdinalIgnoreCase)))
                .Select(sequence => sequence.Name)),
            source.TriggerSequenceName);

        DirectionBox.SelectionChanged += (_, _) => UpdateTriggerAvailability();
        ModeBox.SelectionChanged += (_, _) => UpdateCaseAvailability();
        UpdateTriggerAvailability();
        UpdateCaseAvailability();
        SetToolTip(EventBox, "RuleEventToolTip", "Event: count matches in Events.");
        SetToolTip(HighlightBox, "RuleHighlightToolTip", "Highlight: color matching lines in the log view.");
        SetToolTip(FilterBox, "RuleFilterToolTip", "Filter: make this rule available in the Filter dropdown.");
        SetToolTip(ModeBox, "RuleModeToolTip",
            "The rule runs only in the selected app mode. Terminal matches decoded text; HEX matches raw bytes.");
        SetToolTip(CaseBox, "RuleCaseToolTip", "Case-sensitive Terminal matching. Ignored when Mode is HEX.");
        SetToolTip(TrayBox, "RuleTrayNotificationToolTip",
            "Windows tray balloon. OFF by default. Events are grouped per rule.");
        SetToolTip(SoundBox, "RuleSoundNotificationToolTip",
            "Play one Windows alert sound per grouped notification. OFF by default.");
        SetToolTip(PopupBox, "RulePopupNotificationToolTip",
            "Show a non-blocking in-app popup for 8 seconds. OFF by default.");
        SetToolTip(CooldownBox, "RuleNotificationCooldownToolTip",
            "Seconds between notifications for this rule (5-86400). Default: 30 seconds.");
        SetToolTip(TriggerSequenceBox, "RuleTriggerSequenceToolTip",
            "Create a sequence with steps on the Sequences tab, then select it here. Matching RX data runs it automatically, even when Event is unchecked. (none) disables it. Unavailable for TX-only rules; additional triggers are ignored while any sequence is running.");
    }

    public LogRule? Rule { get; private set; }

    internal void UseForAnalysis()
    {
        NotificationOptions.Visibility = CooldownOptions.Visibility = SequenceOptions.Visibility = Visibility.Collapsed;
        TriggerSequenceHint.Visibility = Visibility.Collapsed;
        TrayBox.IsChecked = SoundBox.IsChecked = PopupBox.IsChecked = false;
        TriggerSequenceBox.SelectedIndex = 0;
    }

    private void UpdatePreview()
    {
        var (foreground, background) = RuleColors.Preview(_foreground.Selected, _background.Selected, ActualTheme == ElementTheme.Light);
        ColorPreview.Background = new SolidColorBrush(background);
        PreviewText.Foreground = new SolidColorBrush(foreground);
        AppToolTipService.SetToolTip(ColorPreview,
            $"{RuleColors.Field(false)} · {RuleColors.Label(_foreground.Selected)}\n{RuleColors.Field(true)} · {RuleColors.Label(_background.Selected)}");
    }

    private void Editor_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // On the first stretch layout WinUI can leave the buttons at the
        // natural width of the hint, even after the form fills the dialog.
        if (GetTemplateChild("DialogSpace") is Grid body && GetTemplateChild("CommandSpace") is Grid footer &&
            body.ActualWidth > 0 && footer.Width != body.ActualWidth)
            footer.Width = body.ActualWidth;
    }

    private HighlightMatchDirection SelectedDirection =>
        DirectionBox.SelectedItem is HighlightMatchDirection direction ? direction : HighlightMatchDirection.Both;

    private void UpdateTriggerAvailability()
    {
        TriggerSequenceBox.IsEnabled = CommandSequenceTriggerPolicy.SupportsRxTrigger(SelectedDirection);
        if (!TriggerSequenceBox.IsEnabled)
        {
            TriggerSequenceBox.SelectedIndex = 0;
            TriggerSequenceHint.Text = UiText.Get("RuleTriggerSequenceTxOnlyHint",
                "Unavailable for TX-only rules. Choose RxOnly or Both to enable RX triggers.");
        }
        else if (TriggerSequenceBox.Items.Count <= 1)
        {
            TriggerSequenceHint.Text = UiText.Get("RuleTriggerSequenceEmptyHint",
                "Create a sequence with steps on the Sequences tab, then select it here to run when RX matches.");
        }
        else
        {
            TriggerSequenceHint.Text = UiText.Get("RuleTriggerSequenceHint",
                "Run the selected command sequence when RX matches this rule. (none) disables it.");
        }
    }

    private void Regex_Click(object sender, RoutedEventArgs args) => UpdateCaseAvailability();

    private void UpdateCaseAvailability()
    {
        CaseBox.IsEnabled = ModeBox.SelectedIndex != 1;
        RegexBox.IsEnabled = CaseBox.IsEnabled;
        RegexHint.Visibility = RegexBox.IsEnabled && RegexBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RegexHint.Text = UiText.Get("RuleRegexHint", "Regex checks completed Terminal lines (up to 16,384 characters). Example: ERROR|WARN or temp=\\d+. Lookarounds/backreferences are unsupported; empty matches are ignored.");
        KeywordBox.PlaceholderText = RegexBox.IsEnabled && RegexBox.IsChecked == true
            ? UiText.Get("RuleRegexExample", "ERROR|WARN or temp=\\d+")
            : UiText.Get("RuleKeywordExample", "ERROR or 49 4E");
    }

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(KeywordBox.Text))
        {
            ShowError(args, KeywordBox, UiText.Get("ValidationKeywordRequired", "Keyword is required."));
            return;
        }

        if (!int.TryParse(PriorityBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority))
        {
            ShowError(args, PriorityBox, UiText.Get("ValidationRulePriorityRange",
                "Priority must be a whole number between -2147483648 and 2147483647."));
            return;
        }

        if (!int.TryParse(CooldownBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cooldown) ||
            cooldown < RuleNotificationLimits.MinCooldownSeconds || cooldown > RuleNotificationLimits.MaxCooldownSeconds)
        {
            ShowError(args, CooldownBox, UiText.Get("ValidationNotificationCooldownRange",
                "Notify cooldown must be between 5 and 86400 seconds (24 hours)."));
            return;
        }

        var pattern = new LogRule
        {
            Keyword = KeywordBox.Text, Mode = ModeBox.SelectedIndex == 1 ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal,
            UseRegex = RegexBox.IsEnabled && RegexBox.IsChecked == true, CaseSensitive = CaseBox.IsChecked == true
        };
        if (!LogRuleValidation.TryValidatePattern(pattern, out var patternError))
        {
            if (pattern.UseRegex)
            {
                patternError = pattern.Keyword.Length > RuleRegex.MaxPatternLength
                    ? UiText.Format("RuleRegexLength", "Use up to {0:N0} characters for a regular expression.", RuleRegex.MaxPatternLength)
                    : UiText.Get("RuleRegexInvalid", "Check brackets and escapes. Lookarounds and backreferences are not supported.");
            }
            ShowError(args, KeywordBox, patternError);
            return;
        }

        var sequence = TriggerSequenceBox.SelectedItem as string;
        Rule = new LogRule
        {
            Name = NameBox.Text,
            Keyword = KeywordBox.Text,
            Enabled = EnabledBox.IsChecked == true,
            CaseSensitive = CaseBox.IsChecked == true,
            UseRegex = RegexBox.IsEnabled && RegexBox.IsChecked == true,
            UseForEvent = EventBox.IsChecked == true,
            UseForHighlight = HighlightBox.IsChecked == true,
            UseAsViewFilter = FilterBox.IsChecked == true,
            Mode = ModeBox.SelectedIndex == 1 ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal,
            MatchDirection = SelectedDirection,
            ForegroundColor = _foreground.Selected,
            BackgroundColor = _background.Selected == RuleColors.None ? null : _background.Selected,
            Priority = priority,
            NotificationCooldownSeconds = cooldown,
            TrayNotificationEnabled = TrayBox.IsChecked == true,
            SoundNotificationEnabled = SoundBox.IsChecked == true,
            PopupNotificationEnabled = PopupBox.IsChecked == true,
            TriggerSequenceName = TriggerSequenceBox.IsEnabled && sequence != "(none)" ? sequence : null
        };
    }

    private void ShowError(ContentDialogButtonClickEventArgs args, Control input, string message)
    {
        args.Cancel = true;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        input.Focus(FocusState.Programmatic);
    }

    private static void SetOptions(ComboBox box, IEnumerable<string> options, string? selected)
    {
        var values = options.ToArray();
        box.ItemsSource = values;
        box.SelectedItem = values.FirstOrDefault(v => string.Equals(v, selected, StringComparison.OrdinalIgnoreCase))
            ?? values.FirstOrDefault();
    }

    private static void SetToolTip(DependencyObject control, string key, string fallback) =>
        AppToolTipService.SetToolTip(control, UiText.Get(key, fallback));
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Views;

/// <summary>One set of choices for the rule editor and the table's quick picker.</summary>
internal sealed class RuleColorPalette
{
    private readonly Grid _host;
    private readonly RadioButton[] _buttons;
    private readonly bool _background;
    private int _columns;

    public string Selected { get; private set; }
    public RadioButton SelectedButton => _buttons.First(button => button.IsChecked == true);
    public event Action<string>? Picked;

    public RuleColorPalette(Grid host, IEnumerable<string> presets, bool background, string? selected)
    {
        _host = host;
        _background = background;
        var keys = RuleColors.Choices(presets, background);
        var initial = RuleColors.Key(selected, background);
        Selected = keys.FirstOrDefault(key => key.Equals(initial, StringComparison.OrdinalIgnoreCase)) ?? keys[0];
        _buttons = new RadioButton[keys.Length];
        host.ColumnSpacing = host.RowSpacing = 3;
        host.XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled;
        host.TabFocusNavigation = KeyboardNavigationMode.Once;
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var label = RuleColors.Label(key);
            var button = new RadioButton
            {
                Tag = key,
                Style = (Style)Application.Current.Resources[i == 0 ? "RuleColorResetStyle" : "RuleColorChoiceStyle"],
                Content = i == 0 ? label : new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Child = new FontIcon { Glyph = "\uE73E", FontSize = 12, IsHitTestVisible = false }
                }
            };
            AutomationProperties.SetName(button, $"{RuleColors.Field(background)} · {label}");
            AppToolTipService.SetToolTip(button, label);
            _buttons[i] = button;
            host.Children.Add(button);
            button.Checked += (_, _) =>
            {
                if (Selected == key) return;
                Selected = key;
                MarkSelection();
                Picked?.Invoke(key);
            };
            button.PreviewKeyDown += ConfirmChoice;
        }
        ArrangeChoices();
        RefreshColors();
        MarkSelection();
        host.SizeChanged += (_, _) => ArrangeChoices();
        host.ActualThemeChanged += (_, _) => RefreshColors();
    }

    private void ArrangeChoices()
    {
        // Keep the targets usable when a split pane cannot fit one row.
        var width = _host.ActualWidth;
        var rowWidth = _buttons[0].MinWidth + (_buttons.Length - 1) * (_buttons[0].MinHeight + _host.ColumnSpacing);
        var columns = width > 0 && width < rowWidth
            ? (_buttons.Length + 1) / 2 : _buttons.Length;
        if (columns == _columns) return;
        _columns = columns;
        _host.ColumnDefinitions.Clear();
        _host.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++)
            _host.ColumnDefinitions.Add(new() { Width = i == 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < _buttons.Length; i++)
        {
            if (i % columns == 0) _host.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(_buttons[i], i / columns);
            Grid.SetColumn(_buttons[i], i % columns);
        }
    }

    private void RefreshColors()
    {
        foreach (var button in _buttons)
        {
            if (button.Content is not Border { Child: FontIcon check } tile) continue;
            var color = RuleColors.Resolve((string)button.Tag, _host.ActualTheme == ElementTheme.Light, _background);
            tile.Background = new SolidColorBrush(color);
            check.Foreground = new SolidColorBrush(RuleColors.Contrast(color));
        }
    }

    private void MarkSelection()
    {
        foreach (var button in _buttons)
        {
            var current = (string)button.Tag == Selected;
            button.IsChecked = current;
            if (button.Content is Border tile) tile.Child.Opacity = current ? 1 : 0;
        }
    }

    private void ConfirmChoice(object sender, KeyRoutedEventArgs args)
    {
        if (!AppShortcuts.Matches(AppShortcutAction.ListActivate, args.Key)) return;
        args.Handled = true;
        var button = (RadioButton)sender;
        if (button.IsChecked == true) Picked?.Invoke(Selected);
        else button.IsChecked = true;
    }
}

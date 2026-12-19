using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Views;

/// <summary>A lightweight cell. Only the open picker creates a palette.</summary>
public sealed class RuleColorButton : Button
{
    private readonly Border _chip = new() { CornerRadius = new CornerRadius(3) };
    private readonly TextBlock _caption = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private bool IsBackground => Tag as string == "Background";

    public RuleColorButton()
    {
        var content = new Grid { ColumnSpacing = 3 };
        content.ColumnDefinitions.Add(new());
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _chip.Child = _caption;
        content.Children.Add(_chip);
        var arrow = new FontIcon { Glyph = "\uE70D", FontSize = 9, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1);
        content.Children.Add(arrow);
        Content = content;
        Loaded += (_, _) => Refresh();
        DataContextChanged += (_, _) => Refresh();
        ActualThemeChanged += (_, _) => Refresh();
    }

    private string Selected(LogRule rule) =>
        RuleColors.Key(IsBackground ? rule.BackgroundColor : rule.ForegroundColor, IsBackground);

    private void Refresh()
    {
        if (DataContext is not LogRule rule) return;
        var key = Selected(rule);
        var label = RuleColors.Label(key);
        _caption.Text = label;
        if (key is RuleColors.Default or RuleColors.None)
        {
            _chip.Background = null;
            _caption.ClearValue(TextBlock.ForegroundProperty);
        }
        else
        {
            var color = RuleColors.Resolve(key, ActualTheme == ElementTheme.Light, IsBackground);
            _chip.Background = new SolidColorBrush(color);
            _caption.Foreground = new SolidColorBrush(RuleColors.Contrast(color));
        }
        var description = $"{RuleColors.Field(IsBackground)} · {label}";
        AutomationProperties.SetName(this, $"{rule.Name} · {description}");
        AppToolTipService.SetToolTip(this, description);
    }

    internal void ShowPalette(LogRule rule, IEnumerable<string> presets, Action<string, bool> apply)
    {
        var key = Selected(rule);
        var background = IsBackground;
        var panel = new StackPanel { Width = 256, Spacing = 8, RequestedTheme = ActualTheme };
        var title = new TextBlock { Text = $"{RuleColors.Field(background)} · {RuleColors.Label(key)}", FontSize = 12 };
        var grid = new Grid { Name = "QuickColorChoices" };
        panel.Children.Add(title);
        panel.Children.Add(grid);
        var palette = new RuleColorPalette(grid, presets, background, key);
        var flyout = new Flyout
        {
            Content = panel,
            FlyoutPresenterStyle = (Style)Application.Current.Resources["CompactFlyoutPresenterStyle"]
        };
        var current = palette.SelectedButton;
        var keyboard = FocusState == FocusState.Keyboard;
        if (keyboard) flyout.Opened += (_, _) => current.Focus(FocusState.Keyboard);
        current.Click += (_, _) => flyout.Hide();
        void Commit(string color)
        {
            flyout.Hide();
            if (color != key && ReferenceEquals(DataContext, rule)) apply(color, background);
        }
        palette.Picked += Commit;
        flyout.Closed += (_, _) =>
        {
            palette.Picked -= Commit;
            flyout.Content = null;
        };
        flyout.ShowAt(this);
    }
}

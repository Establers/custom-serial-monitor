using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI;

internal static class SshUi
{
    internal static Style Style(string key) => (Style)Application.Current.Resources[key];

    internal static Button Button(string label, string? name = null) =>
        new() { Content = label, Name = name ?? "", Style = Style("CompactActionButtonStyle") };

    internal static Button IconButton(string key, string fallback, string glyph)
    {
        var button = Button("", key);
        button.Content = new FontIcon { Glyph = glyph, FontSize = 14 };
        LabelIcon(button, UiText.Get(key, fallback));
        return button;
    }

    internal static void LabelIcon(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        AppToolTipService.SetToolTip(button, label);
    }

    internal static TextBox Input(string name, string value = "", int max = 256) => new()
    {
        Name = name, Text = value, MaxLength = max, MinWidth = 0,
        Style = Style("CompactFormTextBoxStyle"), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    };

    internal static PasswordBox PasswordInput(string name)
    {
        var input = new PasswordBox { Name = name, MaxLength = 4096 };
        // The native template gives its inner border a separate minimum of
        // 32 DIPs. Override that resource only inside this compact control.
        input.Resources["TextControlThemeMinHeight"] = Application.Current.Resources["CompactFormFieldHeight"];
        input.Style = Style("CompactFormPasswordBoxStyle");
        return input;
    }

    internal static Grid WithActions(FrameworkElement main, params FrameworkElement[] actions)
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(main);
        foreach (var action in actions)
        {
            Grid.SetColumn(action, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(action);
        }
        return row;
    }

    internal static FileOpenPicker OpenPicker(Window window)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        return picker;
    }

    internal static ContentDialog Dialog(FrameworkElement owner, string title, object content, string accept) => new()
    {
        XamlRoot = owner.XamlRoot, RequestedTheme = owner.ActualTheme,
        Title = title, Content = content, PrimaryButtonText = accept,
        CloseButtonText = UiText.Get("DialogCancel", "Cancel"), DefaultButton = ContentDialogButton.Close
    };

    internal static ScrollViewer Scroll(FrameworkElement owner, FrameworkElement content) => new()
    {
        Content = content, MaxHeight = Math.Clamp(owner.XamlRoot.Size.Height - 220, 120, 560),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
}

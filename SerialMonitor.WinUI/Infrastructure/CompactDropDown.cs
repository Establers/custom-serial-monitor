using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SerialMonitor.WinUI.Infrastructure;

// WinUI sets the popup border independently of the closed ComboBox.
// Keep its built-in positioning, virtualization and keyboard handling.
public static class CompactDropDown
{
    public static readonly DependencyProperty BackgroundProperty = DependencyProperty.RegisterAttached(
        "Background", typeof(Brush), typeof(CompactDropDown), new PropertyMetadata(null, OnBackgroundChanged));

    public static Brush? GetBackground(DependencyObject element) => (Brush?)element.GetValue(BackgroundProperty);
    public static void SetBackground(DependencyObject element, Brush? value) => element.SetValue(BackgroundProperty, value);

    private static void OnBackgroundChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not ComboBox box) return;
        box.DropDownOpened -= ApplySurface;
        if (args.NewValue is not Brush) return;
        box.DropDownOpened += ApplySurface;
        if (box.IsDropDownOpen) ApplySurface(box, EventArgs.Empty);
    }

    private static void ApplySurface(object? sender, object e)
    {
        if (sender is not ComboBox box || VisualTreeHelper.GetChildrenCount(box) == 0 ||
            VisualTreeHelper.GetChild(box, 0) is not FrameworkElement root ||
            root.FindName("PopupBorder") is not Border border) return;

        border.Background = GetBackground(box);
        border.CornerRadius = (CornerRadius)Application.Current.Resources["CompactMenuCornerRadius"];
    }
}

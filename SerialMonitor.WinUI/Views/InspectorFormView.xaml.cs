using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Views;

public sealed partial class InspectorFormView : UserControl
{
    private TextBlock[] _headings = [];

    public InspectorFormView() => InitializeComponent();

    public string Title
    {
        get => NavigationTitle.Text;
        set => NavigationTitle.Text = value;
    }

    public UIElementCollection Sections => SectionStack.Children;

    private void Form_Loaded(object sender, RoutedEventArgs args)
    {
        Loaded -= Form_Loaded;
        // Reuse the localized headings and keep every form control and binding alive.
        _headings = Sections.Select(AutomationProperties.GetLabeledBy).OfType<TextBlock>().ToArray();
        if (_headings.Length != Sections.Count)
        {
            // A section without a heading must still be reachable in the scrolling form.
            WideNavigation.Visibility = CompactSections.Visibility = Visibility.Collapsed;
            SizeChanged -= Form_SizeChanged;
            return;
        }
        var labels = _headings.Select(heading => heading.Text).ToArray();
        CompactSections.ItemsSource = WideSections.ItemsSource = labels;
        WideSections.SelectedIndex = 0;
        UpdateNavigation(ActualWidth);
    }

    private void Section_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (WideSections.SelectedIndex < 0)
        {
            WideSections.SelectedItem = args.RemovedItems.FirstOrDefault();
            return;
        }
        for (var i = 0; i < Sections.Count; i++)
            Sections[i].Visibility = i == WideSections.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        AppToolTipService.SetToolTip(CompactSections, AppToolTipService.GetToolTip(_headings[WideSections.SelectedIndex]));
        FormScrollViewer.ChangeView(0, 0, null, true);
    }

    private void Form_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateNavigation(args.NewSize.Width);

    private void UpdateNavigation(double width)
    {
        var compact = width < 680;
        WideNavigation.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactSections.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        foreach (var heading in _headings) heading.Visibility = WideNavigation.Visibility;
    }
}

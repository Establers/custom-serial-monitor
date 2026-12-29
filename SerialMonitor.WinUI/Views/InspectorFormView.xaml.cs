using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class InspectorFormView : UserControl
{
    private (InspectorSection Id, Border Page, TextBlock Heading)[] _pages = [];

    public InspectorFormView() => InitializeComponent();

    public string Title
    {
        get => NavigationTitle.Text;
        set => NavigationTitle.Text = value;
    }

    public UIElementCollection Sections => SectionStack.Children;

    internal void DefineSections(params (InspectorSection Id, Border Page, TextBlock Heading)[] pages)
    {
        _pages = pages;
        foreach (var page in pages) AutomationProperties.SetLabeledBy(page.Page, page.Heading);
        var labels = pages.Select(page => page.Heading.Text).ToArray();
        CompactSections.ItemsSource = WideSections.ItemsSource = labels;
        WideSections.SelectedIndex = 0;
    }

    internal void ShowSection(InspectorSection section)
    {
        var index = Array.FindIndex(_pages, page => page.Id == section);
        if (index < 0) return;
        WideSections.SelectedIndex = index;
        FormScrollViewer.ChangeView(0, 0, null, true);
    }

    private void Section_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (WideSections.SelectedIndex < 0)
        {
            WideSections.SelectedItem = args.RemovedItems.FirstOrDefault();
            return;
        }
        var selected = _pages[WideSections.SelectedIndex];
        foreach (var page in _pages)
            page.Page.Visibility = page.Id == selected.Id ? Visibility.Visible : Visibility.Collapsed;
        AppToolTipService.SetToolTip(CompactSections, AppToolTipService.GetToolTip(selected.Heading));
        FormScrollViewer.ChangeView(0, 0, null, true);
    }

    private void Form_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Reserve the title and one standard navigation row per section.
        var compact = args.NewSize.Width < 680 || args.NewSize.Height < 32 + 28 * _pages.Length;
        WideNavigation.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactSections.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        foreach (var page in _pages) page.Heading.Visibility = WideNavigation.Visibility;
    }
}

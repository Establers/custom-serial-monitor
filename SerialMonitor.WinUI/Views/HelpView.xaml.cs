using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Views;

public sealed partial class HelpView : UserControl
{
    private readonly List<(HelpSection Section, Expander Panel, ItemsControl Rows)> _sections = [];
    private HashSet<Expander>? _expandedBeforeSearch;

    internal event Action<HelpTab, InspectorSection?>? Navigate;

    public HelpView() => InitializeComponent();

    private void HelpView_Loaded(object sender, RoutedEventArgs args)
    {
        if (_sections.Count != 0 || DataContext is not MainViewModel main) return;

        var guide = main.Help;
        _sections.Add((guide.Start, Start, Steps));
        _sections.Add((guide.Features, Features, Tabs));
        _sections.Add((guide.Tasks, Tasks, Actions));
        _sections.Add((guide.Shortcuts, Shortcuts, Keys));
        _sections.Add((guide.Questions, Questions, Answers));
        foreach (var (section, panel, rows) in _sections)
        {
            panel.Header = section.Title;
            // Defer creating the longer lists until opened or matched by a search.
            if (panel.IsExpanded) rows.ItemsSource = section.Topics;
            panel.Expanding += (_, _) => rows.ItemsSource ??= section.Topics;
        }
    }

    private void Query_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_sections.Count == 0) return;

        var words = Query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var searching = words.Length > 0;
        if (searching)
            _expandedBeforeSearch ??= _sections.Where(s => s.Panel.IsExpanded).Select(s => s.Panel).ToHashSet();

        var any = false;
        foreach (var (section, panel, rows) in _sections)
        {
            var matches = section.Find(words);
            var visible = matches.Length > 0;
            any |= visible;
            panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (searching)
            {
                rows.ItemsSource = matches;
                panel.IsExpanded = visible;
            }
            else if (_expandedBeforeSearch is not null)
            {
                panel.IsExpanded = _expandedBeforeSearch.Contains(panel);
                rows.ItemsSource = panel.IsExpanded ? section.Topics : null;
            }
        }
        if (!searching) _expandedBeforeSearch = null;
        Empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void OpenTab_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: HelpTopic { Tab: { } tab } topic }) Navigate?.Invoke(tab, topic.Section);
    }
}

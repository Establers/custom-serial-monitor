using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SerialMonitor.WinUI.Infrastructure;

/// <summary>Code-built equivalent of the Auto,* grids used by the XAML editors.</summary>
internal static class CompactForm
{
    internal static Grid Row(string caption, FrameworkElement input, bool shortLabel = false) =>
        Row(new TextBlock { Text = caption }, input, shortLabel);

    internal static Grid Row(TextBlock label, FrameworkElement input, bool shortLabel = false, Button? action = null)
    {
        var resources = Application.Current.Resources;
        label.Style = (Style)resources[shortLabel ? "CompactShortLabelStyle" : "CompactFormLabelStyle"];
        AutomationProperties.SetLabeledBy(input, label);
        var row = new Grid { Style = (Style)resources["CompactFormGridStyle"] };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(label);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        if (action is not null)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(action, 2);
            row.Children.Add(action);
        }
        return row;
    }
}

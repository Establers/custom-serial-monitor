using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SerialMonitor.WinUI;

public sealed partial class MainWindow
{
    private bool _splitMode;
    private (Thickness Padding, double Spacing, Thickness Commands) _singlePaneLayout;

    internal void UpdateTxDestination() =>
        TxDestination.Text = _splitMode && Model.TabPort.Length > 0 ? $"TX · {Model.TabPort}" : "TX";

    // Leave the terminal and TX editor in their original visual tree. Only the tool
    // panel and status strip use the window-wide rows while groups are visible.
    internal void SetSplitPresentation(Grid? tools, bool showInspector)
    {
        var split = tools is not null;
        if (_splitMode != split)
        {
            InterruptInspectorInteraction();
            _splitMode = split;
            var normal = split ? Visibility.Collapsed : Visibility.Visible;
            QuickBar.Visibility = InspectorResizeHandle.Visibility = InspectorResizeTrack.Visibility = normal;
            InspectorDockHandle.Visibility = normal;
            if (tools is not null)
            {
                _singlePaneLayout = (Root.Padding, Root.RowSpacing, CommandsPanel.Margin);
                // ArrangeWorkspace reserves the tab strip again after switching modes.
                Root.Padding = default;
                Root.RowSpacing = 0;
                CommandsPanel.Margin = new Thickness(0, 2, 0, 0);
                InspectorPanel.DataContext = StatusFooter.DataContext = Model;
                MainContentGrid.Children.Remove(InspectorPanel);
                Root.Children.Remove(StatusFooter);
                Grid.SetColumn(InspectorPanel, 0);
                Grid.SetRow(InspectorPanel, 0);
                Grid.SetRowSpan(InspectorPanel, 1);
                Grid.SetRow(StatusFooter, 1);
                tools.Children.Add(InspectorPanel);
                tools.Children.Add(StatusFooter);
                // These surfaces no longer route keys through this tab's Root.
                InspectorPanel.PreviewKeyDown += Root_PreviewSavedCommandKeyDown;
                InspectorPanel.KeyDown += Root_KeyDown;
                StatusFooter.PreviewKeyDown += Root_PreviewSavedCommandKeyDown;
                StatusFooter.KeyDown += Root_KeyDown;
                InspectorColumn.Width = InspectorSplitterColumn.Width = new GridLength(0);
                ContentInspectorRow.Height = ContentResizeHandleRow.Height = new GridLength(0);
                LogColumn.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(LogPanel, 0);
                Grid.SetColumn(CommandsPanel, 0);
            }
            else
            {
                var padding = _singlePaneLayout.Padding;
                Root.Padding = new Thickness(padding.Left, 0, padding.Right, padding.Bottom);
                Root.RowSpacing = _singlePaneLayout.Spacing;
                CommandsPanel.Margin = _singlePaneLayout.Commands;
                var parent = (Grid)InspectorPanel.Parent;
                InspectorPanel.PreviewKeyDown -= Root_PreviewSavedCommandKeyDown;
                InspectorPanel.KeyDown -= Root_KeyDown;
                StatusFooter.PreviewKeyDown -= Root_PreviewSavedCommandKeyDown;
                StatusFooter.KeyDown -= Root_KeyDown;
                parent.Children.Remove(InspectorPanel);
                parent.Children.Remove(StatusFooter);
                InspectorPanel.ClearValue(DataContextProperty);
                StatusFooter.ClearValue(DataContextProperty);
                MainContentGrid.Children.Insert(MainContentGrid.Children.IndexOf(InspectorResizeTrack), InspectorPanel);
                Grid.SetRow(StatusFooter, 2);
                Root.Children.Add(StatusFooter);
                StatusFooter.Visibility = Visibility.Visible;
                ApplyInspectorLayout();
            }
            UpdateTxDestination();
            ArrangeToolbar();
            ArrangeCommands(CommandsPanel.ActualWidth);
        }
        if (!split) return;
        StatusFooter.Visibility = _backgroundTab ? Visibility.Collapsed : Visibility.Visible;
        InspectorPanel.Visibility = InspectorTabView.Visibility =
            !_backgroundTab && showInspector ? Visibility.Visible : Visibility.Collapsed;
        UpdateEventStatisticsVisibility();
    }
}

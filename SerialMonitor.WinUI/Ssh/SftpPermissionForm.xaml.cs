using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class SftpPermissionForm : UserControl
{
    private readonly List<CheckBox> _boxes = [];
    private readonly string _original;
    private readonly ContentDialog _dialog;
    private bool _updating;
    internal string Mode => SftpMode.Text;

    internal SftpPermissionForm(ContentDialog dialog, RemoteEntry entry, Style icon)
    {
        InitializeComponent();
        _dialog = dialog;
        _original = entry.Mode!;
        ItemIcon.Style = icon;
        ParentPath.Text = entry.Path[..^entry.Name.Length];
        ItemName.Text = entry.Name;
        Original.Text = UiText.Format("SftpModeLabel", "Current {0}", _original);
        RestoreLabel.Text = UiText.Get("SftpRestoreMode", "Revert");
        AutomationProperties.SetName(SftpMode, UiText.Get("SftpNewMode", "New permissions (octal)"));
        SftpModeError.Text = UiText.Get("SftpModeHint", "Enter three digits from 0 to 7, for example 755.");
        if (entry.Directory)
        {
            FolderHint.Text = UiText.Get("SftpModeFolder", "Only this folder changes. Execute allows entering it.");
            FolderHint.Visibility = Visibility.Visible;
        }
        BuildGrid();
        SftpRestoreMode.Click += (_, _) => SftpMode.Text = _original;
        SftpMode.GotFocus += (_, _) => SftpMode.SelectAll();
        SftpMode.Text = _original;
        SftpMode.TextChanging += (_, _) => FromText();
        FromText();
    }

    private void BuildGrid()
    {
        string[] who = [UiText.Get("SftpOwner", "Owner"), UiText.Get("SftpGroup", "Group"), UiText.Get("SftpOthers", "Others")];
        string[] rights = [UiText.Get("SftpRead", "Read"), UiText.Get("SftpWrite", "Write"), UiText.Get("SftpExecute", "Execute")];
        void Place(FrameworkElement control, int row, int column)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            control.HorizontalAlignment = column == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            control.VerticalAlignment = VerticalAlignment.Center;
            control.Margin = new Thickness(column == 0 ? 12 : 0, row == 0 ? 6 : 3, 0, row == 0 ? 6 : 3);
            Rights.Children.Add(control);
        }
        Place(new TextBlock { Text = UiText.Get("SftpSubject", "Class"), FontSize = 12 }, 0, 0);
        for (var i = 0; i < 3; i++)
        {
            Place(new TextBlock { Text = $"{rights[i]} ({4 >> i})", FontSize = 12 }, 0, i + 1);
            Place(new TextBlock { Text = who[i], FontSize = 13 }, i + 1, 0);
            for (var j = 0; j < 3; j++)
            {
                var box = new CheckBox { Name = $"Permission{i}{j}", Style = SshUi.Style("CompactCheckBoxStyle") };
                AutomationProperties.SetName(box, $"{who[i]} · {rights[j]}");
                _boxes.Add(box);
                Place(box, i + 1, j + 1);
                box.Checked += FromBoxes;
                box.Unchecked += FromBoxes;
            }
        }
    }

    private void FromBoxes(object sender, RoutedEventArgs args)
    {
        if (_updating) return;
        var bits = 0;
        foreach (var box in _boxes) bits = (bits << 1) | (box.IsChecked == true ? 1 : 0);
        SftpMode.Text = Convert.ToString(bits, 8).PadLeft(3, '0');
    }

    private void FromText()
    {
        var valid = SftpService.IsPermissionMode(Mode);
        _dialog.IsPrimaryButtonEnabled = valid && Mode != _original;
        SftpRestoreMode.IsEnabled = Mode != _original;
        SftpModeError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        SftpSymbolicMode.Text = "";
        if (!valid) return;
        var bits = Convert.ToInt32(Mode, 8);
        var symbolic = "rwxrwxrwx".ToCharArray();
        _updating = true;
        for (var i = 0; i < _boxes.Count; i++)
        {
            var enabled = (bits & (256 >> i)) != 0;
            _boxes[i].IsChecked = enabled;
            if (!enabled) symbolic[i] = '-';
        }
        _updating = false;
        SftpSymbolicMode.Text = new string(symbolic);
    }
}

using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

public sealed partial class SshActionHeading : UserControl
{
    public SshActionHeading() => InitializeComponent();

    internal void SetTarget(string glyph, string title, SshProfile profile)
    {
        Icon.Glyph = glyph;
        Heading.Text = title;
        Address.Text = profile.DisplayAddress();
        AppToolTipService.SetToolTip(Address, Address.Text);
    }
}

namespace SerialMonitor.WinUI.Models;

// Profiles contain only serial tabs. Branches whose tabs were SSH-only are pruned on save.
public sealed class TabLayoutSettings
{
    public List<Guid>? TabIds { get; set; }
    public Guid SelectedId { get; set; }
    public bool Stacked { get; set; }
    public double Fraction { get; set; } = .5;
    public TabLayoutSettings? First { get; set; }
    public TabLayoutSettings? Second { get; set; }

    internal Guid FirstSelection => First?.FirstSelection ?? SelectedId;
}

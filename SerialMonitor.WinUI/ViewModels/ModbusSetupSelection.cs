using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed class ModbusSetupChoice(string key, string name, string detail, string action, bool selected, bool enabled = true)
    : ViewModelBase
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public string Action => Enabled && !Selected ? UiText.Get("ModbusSetupSkip", "Skip") : action;
    public string Description => $"{Name} · {Detail} · {Action}".TrimEnd(' ', '·');
    public bool Enabled { get; } = enabled;
    private bool _selected = selected;
    public bool Selected
    {
        get => _selected;
        set
        {
            if (!Enabled || !SetProperty(ref _selected, value)) return;
            OnPropertyChanged(nameof(Action));
            OnPropertyChanged(nameof(Description));
        }
    }
}

internal sealed class ModbusSetupSection : ViewModelBase
{
    public string Key { get; }
    public string Name { get; }
    public List<ModbusSetupChoice> Rows { get; }
    public int Count => Rows.Count(r => r.Selected);
    public string Counter => $"{Count} / {Rows.Count}";
    public bool Enabled => Rows.Any(r => r.Enabled);
    public bool? Checked => Count == 0 ? false : Count == Rows.Count ? true : null;

    internal ModbusSetupSection(string key, string name, IEnumerable<ModbusSetupChoice> rows)
    {
        Key = key;
        Name = name;
        Rows = rows.ToList();
        foreach (var row in Rows) row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(row.Selected)) return;
            OnPropertyChanged(nameof(Checked));
            OnPropertyChanged(nameof(Counter));
            OnPropertyChanged(nameof(Count));
        };
    }

    public void Select(bool value)
    {
        foreach (var row in Rows) row.Selected = value;
    }

    public HashSet<string> SelectedKeys() => Rows.Where(r => r.Selected).Select(r => r.Key).ToHashSet();
}

internal sealed class ModbusSetupSelection
{
    private readonly ModbusSetup _source;
    private readonly ModbusSetupSection _reads, _commands, _products, _line;
    public List<ModbusSetupSection> Sections { get; }
    public int Count => Sections.Sum(s => s.Count);
    public bool AllSelected => Sections.Where(s => s.Enabled).All(s => s.Checked == true);
    private static string Text(string key, string fallback) => UiText.Get("ModbusSetup" + key, fallback);
    private static string Format(string key, string fallback, params object[] values) =>
        UiText.Format("ModbusSetup" + key, fallback, values);

    public ModbusSetupSelection(ModbusRtuViewModel tab, ModbusSetup source, bool importing)
    {
        _source = source;
        var host = tab.SetupHost;
        var links = host?.Protocol.GetMonitorProducts();
        var add = Text("Add", "Add");
        var update = Text("Update", "Update");
        var replace = Text("Change", "Replace");
        _reads = new("Reads", Text("ReadSection", "Read settings"), source.Reads.Groups.Select(g =>
        {
            var s = g.Settings;
            var interval = g.Enabled ? Format("Auto", "Auto {0} ms", s.IntervalMs) : Text("Excluded", "Excluded from automatic reads");
            var action = tab.PollingGroupsVisibility == Microsoft.UI.Xaml.Visibility.Collapsed ? replace :
                tab.PollingGroups.Any(r => r.Id == g.Id) ? update : add;
            var name = source.SingleRange ? Text("Single", "Single range") : g.Name;
            return new ModbusSetupChoice(g.Id, string.IsNullOrWhiteSpace(name) ? $"ID {s.UnitId}" : name,
                $"ID {s.UnitId} · FC{s.Function:00} · {s.Address}–{s.Address + s.Quantity - 1} · {interval}",
                importing ? action : Format("Items", "{0} items", s.Items.Count), true);
        }));
        _products = new("Products", Text("ProductSection", "Monitoring · linked products"),
            (source.Products ?? []).SelectMany(p => p.UnitIds.Select(id =>
                new ModbusSetupChoice(id.ToString(), p.Product.Name,
                    Format("Linked", "ID {0} · {1} points", id, p.Product.Points.Count),
                    importing ? links?.ContainsKey(id) == true ? replace : Text("Link", "Link") : "", true))));
        _commands = new("Commands", Text("WriteSection", "Write commands"),
            (source.Commands?.Commands ?? []).Select(command =>
                new ModbusSetupChoice(command.Id, string.IsNullOrWhiteSpace(command.Name) ? "—" : command.Name,
                    string.Join("\n", command.Steps.Select(Step)),
                    importing ? tab.CommandChoices.Any(c => c.Id == command.Id) ? update : add : "", !importing)));

        var local = host?.Line;
        var line = source.Line;
        var same = importing && line == local;
        var enabled = !importing || (!same && host?.CanChangeLine == true);
        _line = new("Line", Text("LineSection", "Serial settings"), line is null ? Array.Empty<ModbusSetupChoice>() :
            new[] { new ModbusSetupChoice("Line", Text("Framing", "Baud rate and frame"),
                importing && local is not null && !same ? $"{local.Summary}  →  {line.Summary}" : line.Summary,
                !importing ? "" : same ? Text("Same", "Matches") : enabled ? replace : Text("Locked", "Disconnect first"),
                !importing, enabled) });
        Sections = new[] { _reads, _products, _commands, _line }.Where(s => s.Rows.Count > 0).ToList();
    }

    private static string Step(ModbusCommandStep step)
    {
        var item = step.Item;
        var address = item.RegisterCount == 1 ? $"{item.Address}" : $"{item.Address}–{item.Address + 1}";
        var check = step.Verification;
        var verification = check.Mode switch
        {
            ModbusCommandVerificationMode.ReadBack => UiText.Get("ModbusCommandCheckReadBack", "Read back"),
            ModbusCommandVerificationMode.AcknowledgementOnly => UiText.Get("ModbusCommandCheckAck", "ACK only"),
            _ => $"{UiText.Get("ModbusCommandCheckStatus", "Status")} FC{check.Function:00} · {check.Address}"
        };
        return $"ID {step.UnitId} · FC{step.BuildPacket()[1]:00} · {address} ← {step.Value} {item.Unit}".TrimEnd() + " · " + verification;
    }

    public ModbusSetup SelectedSetup()
    {
        if (Count == 0) throw new InvalidOperationException(Text("Choose", "Select at least one item."));
        var groups = _reads.SelectedKeys();
        var commands = _commands.SelectedKeys();
        var devices = _products.SelectedKeys();
        var reads = _source.Reads.Clone();
        reads.Groups.RemoveAll(g => !groups.Contains(g.Id));
        if (reads.SelectedGroupId is not { } id || !groups.Contains(id))
            reads.SelectedGroupId = reads.Groups.FirstOrDefault()?.Id;
        var writes = commands.Count == 0 ? null : _source.Commands!.Clone();
        if (writes is not null)
        {
            writes.Commands.RemoveAll(c => !commands.Contains(c.Id));
            if (writes.SelectedCommandId is { } selected && !commands.Contains(selected)) writes.SelectedCommandId = null;
        }
        var products = (_source.Products ?? []).Select(p =>
            p with { UnitIds = p.UnitIds.Where(unit => devices.Contains(unit.ToString())).ToArray() })
            .Where(p => p.UnitIds.Length > 0).ToArray();
        return new(ModbusSetup.CurrentFormat, _source.SingleRange && groups.Count != 0, reads, writes,
            _line.Count > 0 ? _source.Line : null) { Products = products };
    }
}

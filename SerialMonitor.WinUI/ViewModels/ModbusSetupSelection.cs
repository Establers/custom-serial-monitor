using Microsoft.UI.Xaml;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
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
    public ModbusSetupChoice? Single => Rows.Count == 1 ? Rows[0] : null;
    public Visibility SingleVisibility => Single is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ListVisibility => Single is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NameVisibility => Single is not null && Key != "Line" ? Visibility.Visible : Visibility.Collapsed;
    public List<ModbusSetupChoice>? Children => Single is null ? Rows : null;
    public int Count => Rows.Count(r => r.Selected);
    public string Counter => $"{Count} / {Rows.Count}";
    public bool Enabled => Rows.Any(r => r.Enabled);
    public bool? Checked => Count == 0 ? false : Count == Rows.Count ? true : null;
    public bool AllAvailableSelected => Rows.All(r => !r.Enabled || r.Selected);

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
    private readonly ModbusSetupSection _reads, _commands, _products, _simulator, _line;
    private readonly ModbusSetupProduct? _lastValues;
    public bool IncludesSimulator => _simulator.Count != 0;
    public bool CanUseLastValues => IncludesSimulator && _lastValues is not null;
    public List<ModbusSetupSection> Sections { get; }
    public int Count => Sections.Sum(s => s.Count);
    public bool AllSelected => Sections.All(s => s.AllAvailableSelected);
    private static string Text(string key, string fallback) => UiText.Get("ModbusSetup" + key, fallback);
    private static string Format(string key, string fallback, params object[] values) =>
        UiText.Format("ModbusSetup" + key, fallback, values);

    public ModbusSetupSelection(ModbusRtuViewModel tab, ModbusSetup source, bool importing)
    {
        _source = source;
        var host = tab.SetupHost;
        var links = host?.Protocol.GetMonitorProducts();
        var device = source.Products?.SingleOrDefault(p => p.Simulator is not null);
        _lastValues = importing ? null : device?.WithLastValues;
        var simulatorFirst = device is not null && host?.Protocol.IsSensorSelected == true;
        var simulatorOnly = simulatorFirst && importing;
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
                importing ? action : Format("Items", "{0} items", s.Items.Count), !simulatorOnly);
        }));
        _products = new("Products", Text("ProductSection", "Monitoring · linked products"),
            (source.Products ?? []).SelectMany(p => p.UnitIds.Select(id =>
                new ModbusSetupChoice(id.ToString(), p.Product.Name,
                    Format("Linked", "ID {0} · {1} points", id, p.Product.Points.Count),
                    importing ? links?.ContainsKey(id) == true ? replace : Text("Link", "Link") : "", !simulatorOnly))));
        _commands = new("Commands", Text("WriteSection", "Write commands"),
            (source.Commands?.Commands ?? []).Select(command =>
                new ModbusSetupChoice(command.Id, string.IsNullOrWhiteSpace(command.Name) ? "—" : command.Name,
                    string.Join("\n", command.Steps.Select(Step)),
                    importing ? tab.CommandChoices.Any(c => c.Id == command.Id) ? update : add : "", !importing)));

        var simulatorRows = new List<ModbusSetupChoice>();
        if (device?.Simulator is { } simulation)
        {
            var product = device.Product;
            var test = simulation.TestMode == ModbusResponseTestMode.Delay
                ? Format("TestDelay", "Extra delay {0} ms", simulation.ExtraDelayMs)
                : host?.Protocol.Sensor?.TestModes[(int)simulation.TestMode] ?? simulation.TestMode.ToString();
            var detail = Format("SimulatorDetail", "ID {0} · {1} points · Base delay {2} ms · {3}",
                product.UnitId, product.Points.Count, product.ResponseDelayMs, test);
            var only = _reads.Rows.Count + _commands.Rows.Count + _products.Rows.Count == 0;
            var selected = !importing || simulatorFirst || only;
            simulatorRows.Add(new("Simulator", product.Name, detail,
                importing ? Text("SelectProduct", "Select product") : "", selected));
        }
        _simulator = new("Simulator", Text("SimulatorSection", "Device simulator"), simulatorRows);

        var local = host?.Line;
        var line = source.Line;
        var same = importing && line == local;
        var enabled = !importing || (!same && host?.CanChangeLine == true);
        _line = new("Line", Text("LineSection", "Serial settings"), line is null ? Array.Empty<ModbusSetupChoice>() :
            new[] { new ModbusSetupChoice("Line", Text("Framing", "Baud rate and frame"),
                importing && local is not null && !same ? $"{local.Summary}  →  {line.Summary}" : line.Summary,
                !importing ? "" : same ? Text("Same", "Matches") : enabled ? replace : Text("Locked", "Disconnect first"),
                !importing, enabled) });
        var sections = new[] { _reads, _products, _simulator, _commands, _line };
        if (!importing)
            foreach (var issue in source.Omissions)
                sections.Single(s => s.Key == issue.Section).Rows.Add(new("", issue.Name ?? Text("Skip", "Skip"),
                    issue.Reason, issue.Name is null ? "" : Text("Skip", "Skip"), false, false));
        Sections = sections.Where(s => s.Rows.Count > 0).OrderByDescending(s => simulatorFirst && s == _simulator).ToList();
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

    public ModbusSetup SelectedSetup(bool useLastValues = false)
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
        var copy = useLastValues && CanUseLastValues ? _lastValues : null;
        var products = (_source.Products ?? []).Select(p => p with
        {
            UnitIds = p.UnitIds.Where(unit => devices.Contains(unit.ToString())).ToArray(),
            Simulator = IncludesSimulator && copy is null ? p.Simulator : null,
            WithLastValues = null
        }).Where(p => p.UnitIds.Length > 0 || p.Simulator is not null).ToArray();
        if (copy is not null) products = [.. products, copy];
        return new(ModbusSetup.FormatFor(products), _source.SingleRange && groups.Count != 0, reads, writes,
            _line.Count > 0 ? _source.Line : null) { Products = products };
    }
}

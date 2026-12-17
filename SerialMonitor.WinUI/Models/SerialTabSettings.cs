using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Models;

// Connection handles, running jobs, TX drafts and automatic send permissions never enter a profile.
public sealed record SerialTabSettings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? SensorProductId { get; set; }
    public int ProtocolRole { get; set; }
    public string Alias { get; set; } = "";
    public SerialSettings Serial { get; set; } = new();
    public SerialSettings? LastConnection { get; set; }
    public LogSettings Log { get; set; } = new();
    public string FileName { get; set; } = "";
    public UiSettings Display { get; set; } = new();
    public EventContextSettings Context { get; set; } = new();
    public BridgeSettings Bridge { get; set; } = new();
    public ModbusMonitorSettings Monitor { get; set; } = new();
    public ModbusPollingSettings? Polling { get; set; }
    public ModbusCommandSettings? Writes { get; set; }
    public Dictionary<int, string>? Products { get; set; }
    public InstanceInputHistory History { get; set; } = new();
    public HashSet<Guid> HiddenCommands { get; set; } = [];
    public HashSet<string> HiddenSequences { get; set; } = [];
    public HashSet<Guid> DisabledRules { get; set; } = [];

    internal static SerialTabSettings Capture(AppProfile profile, SerialTabSettings? previous = null) => new()
    {
        Id = previous?.Id ?? Guid.NewGuid(),
        SensorProductId = previous?.SensorProductId,
        ProtocolRole = previous?.ProtocolRole ?? 0,
        Alias = previous?.Alias ?? "",
        Serial = profile.SerialSettings.Clone(),
        LastConnection = profile.LastSuccessfulSerialSettings?.Clone(),
        Log = profile.LogSettings.Clone(),
        FileName = profile.CurrentSessionName,
        Display = profile.UiSettings.Clone(),
        Context = profile.EventContextSettings.Clone(),
        Bridge = profile.BridgeSettings.Clone(),
        Monitor = profile.ModbusSettings.Clone(),
        Polling = profile.ModbusPolling?.Clone(),
        Writes = profile.ModbusCommands?.Clone(),
        Products = profile.ModbusMonitorProducts is { } products ? new(products) : null,
        History = ProfileInputHistory.Capture(profile),
        HiddenCommands = [.. previous?.HiddenCommands ?? []],
        HiddenSequences = [.. previous?.HiddenSequences ?? []],
        DisabledRules = profile.LogRules.Where(rule => !rule.Enabled).Select(rule => rule.TabRuleId).ToHashSet()
    };

    internal void PrepareDuplicate()
    {
        Id = Guid.NewGuid();
        Serial.PortName = "";
        LastConnection = null;
        FileName = "";
        Bridge.VirtualPortName = "";
        History = new();
        Display.LastSearchText = "";
        Display.SearchHistory = [];
    }

    internal void Normalize()
    {
        if (Id == Guid.Empty) Id = Guid.NewGuid();
        try { Alias = PortAliasService.NormalizeAlias(Alias); }
        catch (ArgumentException) { Alias = ""; }
        History = ProfileInputHistory.Snapshot(History ?? new());
        HiddenCommands ??= [];
        HiddenSequences ??= [];
        DisabledRules ??= [];
    }

    internal AppProfile Expand(AppProfile library)
    {
        var ui = Display.Clone();
        CopyCommonSettings(library.UiSettings, ui);
        var port = ProfileInputHistory.PortKey(Serial.PortName);
        return new AppProfile
        {
            SerialSettings = Serial.Clone(),
            LastSuccessfulSerialSettings = LastConnection?.Clone(),
            LogSettings = Log.Clone(),
            CurrentSessionName = FileName,
            UiSettings = ui,
            BridgeSettings = Bridge.Clone(),
            EventContextSettings = Context.Clone(),
            ModbusSettings = Monitor.Clone(),
            ModbusPolling = Polling?.Clone(),
            ModbusCommands = Writes?.Clone(),
            ModbusMonitorProducts = Products is null ? null : new(Products),
            PortHistoryMigrationVersion = 1,
            PortHistories = new() { [port] = ProfileInputHistory.Snapshot(History) },
            ActiveHistoryPort = port,
            LogRules = Rules(library.LogRules),
            CommandSequences = library.CommandSequences.Where(s => !HiddenSequences.Contains(s.Name)).ToList(),
            SavedCommands = library.SavedCommands.Where(c => !HiddenCommands.Contains(c.LibraryId)).ToList()
        };
    }

    internal List<LogRule> Rules(IEnumerable<LogRule> rules) => rules.Select(rule =>
    {
        var copy = rule.Clone();
        copy.Enabled = !DisabledRules.Contains(rule.TabRuleId);
        return copy;
    }).ToList();

    internal static void CopyCommonSettings(UiSettings from, UiSettings to)
    {
        to.Theme = from.Theme;
        to.XtermFontFamily = from.XtermFontFamily;
        to.XtermFontSize = from.XtermFontSize;
        to.TimestampDisplayFormat = from.TimestampDisplayFormat;
        to.ShowTimestampInLogView = from.ShowTimestampInLogView;
        to.ShowRxTxDirectionPrefixInLogView = from.ShowRxTxDirectionPrefixInLogView;
        to.LogMemoryBudgetMiB = from.LogMemoryBudgetMiB;
        to.BackgroundPresets = from.BackgroundPresets?.Select(p => p.Clone()).ToList();
        if (to.BackgroundPresets is { Count: > 0 }) to.ApplySelectedBackgroundPreset();
    }
}

public sealed class ModbusTemplate
{
    public ModbusPollingSettings? Groups { get; set; }
    public ModbusCommandSettings? Commands { get; set; }
}

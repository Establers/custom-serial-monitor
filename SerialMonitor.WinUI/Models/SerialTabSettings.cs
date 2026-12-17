using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Models;

// Connection handles, running jobs, TX drafts and automatic send permissions never enter a profile.
public sealed record SerialTabSettings
{
    public SerialTabSettings() { }

    // Early tab profiles stored the complete choice as a disabled list alone.
    // An empty RuleOptions object in newer profiles means the tab knew no rules.
    private readonly bool _legacyDisabledList;

    [System.Text.Json.Serialization.JsonConstructor]
    internal SerialTabSettings(Dictionary<Guid, TabRuleOptions>? ruleOptions, HashSet<Guid>? disabledRules)
    {
        _legacyDisabledList = ruleOptions is null && disabledRules is not null;
        RuleOptions = ruleOptions ?? [];
        DisabledRules = disabledRules ?? [];
    }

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
    public Dictionary<Guid, TabRuleOptions> RuleOptions { get; set; } = [];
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
        RuleOptions = CaptureOptions(profile.LogRules),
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
        RuleOptions ??= [];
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
            CommandSequences = [.. library.CommandSequences],
            SavedCommands = [.. library.SavedCommands]
        };
    }

    private static Dictionary<Guid, TabRuleOptions> CaptureOptions(IEnumerable<LogRule> rules)
    {
        var options = new Dictionary<Guid, TabRuleOptions>();
        foreach (var rule in rules) options[rule.TabRuleId] = TabRuleOptions.From(rule);
        return options;
    }

    internal void CaptureRuleOptions(IEnumerable<LogRule> rules)
    {
        RuleOptions = CaptureOptions(rules);
        DisabledRules = rules.Where(rule => !rule.Enabled).Select(rule => rule.TabRuleId).ToHashSet();
    }

    internal List<LogRule> Rules(IEnumerable<LogRule> rules) => rules.Select(rule =>
    {
        var copy = rule.Clone();
        // A rule added while this tab was closed has no local choice yet. In particular,
        // never enable an imported trigger just because it is absent from DisabledRules.
        var known = RuleOptions.TryGetValue(rule.TabRuleId, out var options);
        copy.Enabled = !DisabledRules.Contains(rule.TabRuleId) && (known || _legacyDisabledList || rule.Enabled);
        if (known) options.Apply(copy);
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

// A rule's pattern, style and sequence reference are shared. Its use on a port is local.
public readonly record struct TabRuleOptions(bool Event, bool Highlight, bool Filter, bool CaseSensitive,
    bool Tray, bool Sound, bool Popup)
{
    internal static TabRuleOptions From(LogRule rule) => new(rule.UseForEvent, rule.UseForHighlight,
        rule.UseAsViewFilter, rule.CaseSensitive, rule.TrayNotificationEnabled, rule.SoundNotificationEnabled,
        rule.PopupNotificationEnabled);

    internal void Apply(LogRule rule)
    {
        rule.UseForEvent = Event;
        rule.UseForHighlight = Highlight;
        rule.UseAsViewFilter = Filter;
        rule.CaseSensitive = CaseSensitive;
        rule.TrayNotificationEnabled = Tray;
        rule.SoundNotificationEnabled = Sound;
        rule.PopupNotificationEnabled = Popup;
    }
}

public sealed class ModbusTemplate
{
    public ModbusPollingSettings? Groups { get; set; }
    public ModbusCommandSettings? Commands { get; set; }

    internal int GroupCount => Groups?.Groups?.Count ?? 0;
    internal int CommandCount => Commands?.Commands?.Count ?? 0;

    internal bool IsUsable()
    {
        try
        {
            Groups?.Validate();
            Commands?.Validate();
            return GroupCount > 0 || CommandCount > 0;
        }
        catch (ArgumentException) { return false; }
    }
}

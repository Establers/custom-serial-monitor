using System.Text.Json.Serialization;

namespace SerialMonitor.WinUI.Models;

public enum LogRuleMatchMode
{
    Terminal = 0,
    Hex = 1
}

public sealed class LogRule
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid TabRuleId { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string Keyword { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public bool UseForEvent { get; set; }

    public bool UseForHighlight { get; set; } = true;

    public bool UseAsViewFilter { get; set; }

    public bool CaseSensitive { get; set; }

    public bool UseRegex { get; set; }

    public LogRuleMatchMode Mode { get; set; } = LogRuleMatchMode.Terminal;

    [JsonPropertyName("MatchMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyMatchMode
    {
        get => null;
        set => Mode = string.Equals(value, "Hex", StringComparison.OrdinalIgnoreCase)
            ? LogRuleMatchMode.Hex
            : LogRuleMatchMode.Terminal;
    }

    public HighlightMatchDirection MatchDirection { get; set; } = HighlightMatchDirection.Both;

    public string ForegroundColor { get; set; } = "Default";

    public string? BackgroundColor { get; set; }

    public int Priority { get; set; }

    public bool TrayNotificationEnabled { get; set; }

    public bool SoundNotificationEnabled { get; set; }

    public bool PopupNotificationEnabled { get; set; }

    public int NotificationCooldownSeconds { get; set; } = 30;

    public string? TriggerSequenceName { get; set; }

    [JsonIgnore]
    public string MatchLabel => Mode == LogRuleMatchMode.Hex ? "HEX" : UseRegex ? "Regex" : "Terminal";

    [JsonIgnore]
    public bool RequiresEventDetection => UseForEvent ||
        TrayNotificationEnabled || SoundNotificationEnabled || PopupNotificationEnabled ||
        !string.IsNullOrWhiteSpace(TriggerSequenceName);

    internal bool HasSameDefinition(LogRule other) =>
        Name == other.Name && Keyword == other.Keyword && Mode == other.Mode && UseRegex == other.UseRegex &&
        MatchDirection == other.MatchDirection && ForegroundColor == other.ForegroundColor &&
        BackgroundColor == other.BackgroundColor && Priority == other.Priority &&
        NotificationCooldownSeconds == other.NotificationCooldownSeconds && TriggerSequenceName == other.TriggerSequenceName;

    public LogRule Clone()
    {
        return new LogRule
        {
            TabRuleId = TabRuleId,
            Name = Name,
            Keyword = Keyword,
            Enabled = Enabled,
            UseForEvent = UseForEvent,
            UseForHighlight = UseForHighlight,
            UseAsViewFilter = UseAsViewFilter,
            CaseSensitive = CaseSensitive,
            UseRegex = UseRegex,
            Mode = Mode,
            MatchDirection = MatchDirection,
            ForegroundColor = ForegroundColor,
            BackgroundColor = BackgroundColor,
            Priority = Priority,
            TrayNotificationEnabled = TrayNotificationEnabled,
            SoundNotificationEnabled = SoundNotificationEnabled,
            PopupNotificationEnabled = PopupNotificationEnabled,
            NotificationCooldownSeconds = NotificationCooldownSeconds,
            TriggerSequenceName = TriggerSequenceName
        };
    }
}

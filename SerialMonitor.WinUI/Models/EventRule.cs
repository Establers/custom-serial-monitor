using System.Text.Json.Serialization;

namespace SerialMonitor.WinUI.Models;

public enum EventMatchDirection
{
    RxOnly,
    TxOnly,
    Both,
    DeviceRx,
    ExternalTx
}

public sealed class EventRule
{
    public string Name { get; set; } = string.Empty;

    public string Keyword { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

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

    public EventMatchDirection MatchDirection { get; set; } = EventMatchDirection.RxOnly;

    public string? HighlightColor { get; set; }

    public string? BackgroundColor { get; set; }

    public bool TrayNotificationEnabled { get; set; }

    public bool SoundNotificationEnabled { get; set; }

    public bool PopupNotificationEnabled { get; set; }

    public int NotificationCooldownSeconds { get; set; } = 30;

    public bool ShowInEventList { get; set; } = true;

    public string? TriggerSequenceName { get; set; }

    public bool IsEnabled
    {
        get => Enabled;
        set => Enabled = value;
    }

    public bool IsCaseSensitive
    {
        get => CaseSensitive;
        set => CaseSensitive = value;
    }
}

using System.Text.Json.Serialization;

namespace SerialMonitor.WinUI.Models;

public sealed class TxCommand
{
    public TxCommand()
    {
    }

    public TxCommand(string name, string commandText)
    {
        Name = name;
        CommandText = commandText;
    }

    public Guid LibraryId { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string CommandText { get; set; } = string.Empty;

    // Literal braces in existing commands (JSON, shell arguments) must keep their meaning.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseVariables { get; set; }

    // Older profiles and Global commands use the sending tab's current mode.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TxSendMode? TxMode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; set; }

    [JsonIgnore]
    public string ButtonLabel => (TxMode switch
    {
        TxSendMode.Terminal => "TXT · " + Name,
        TxSendMode.Hex => "HEX · " + Name,
        null => Name,
        _ => "? · " + Name
    }) + (UseVariables ? "…" : "");

    public TxLineEndingMode? LineEndingMode { get; set; }

    public string? OptionalShortcut { get; set; }

    public string SendToolTip
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "Send command";
            }

            var label = string.IsNullOrWhiteSpace(Group) ? ButtonLabel : $"{Group} / {ButtonLabel}";
            return string.IsNullOrWhiteSpace(OptionalShortcut)
                ? $"Send command: {label}"
                : $"Send command: {label} ({OptionalShortcut.Trim()})";
        }
    }
}

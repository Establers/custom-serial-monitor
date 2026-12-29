using System.Text.Json;

namespace SerialMonitor.Core.Automation;

// The CLI, MCP schema and named pipe use the same patch vocabulary. Omitted
// fields on update must stay omitted, including booleans whose value is false.
public static class AutomationRuleInput
{
    public const int MaxChanges = 200;
    public const int MaxBytes = 96 * 1024;
    public const int MaxKeyword = 16_384;
    public static readonly string[] Colors = ["Default", "Red", "Orange", "Yellow", "Green", "Cyan", "Blue", "Magenta", "White", "Gray"];
    public static readonly string[] Switches = ["enabled", "event", "highlight", "filter", "caseSensitive", "regex", "tray", "sound", "popup"];
    public static readonly string[] Numbers = ["priority", "cooldownSeconds"];
    public static readonly string[] Settings = ["mode", "keyword", "direction", "foreground", "background", "triggerSequence", .. Switches, .. Numbers];

    internal static void Validate(JsonElement args)
    {
        if (args.String("revision") is { } revision && (revision.Length != 64 || !revision.All(char.IsAsciiHexDigit)))
            throw Invalid("Use the revision from rule list or a dry run.");
        if (args.String("id") is { } id && !ValidId(id)) throw Invalid("Use a rule id from rule list.");
        if (args.String("sample") is { } sample)
        {
            if (args.String("mode") is null || args.String("direction", "rx") is not ("rx" or "tx") ||
                args.TryGetProperty("enabled", out var enabled) && !enabled.GetBoolean())
                throw Invalid("Test enabled rules with mode terminal or hex and direction rx or tx.");
            if (args.String("mode") == "terminal" && sample.IndexOfAny(['\r', '\n']) >= 0)
                throw Invalid("Provide one Terminal line without a line ending.");
        }
        else if (args.TryGetProperty("direction", out _)) throw Invalid("A sample is required with direction.");
        if (!args.TryGetProperty("changes", out var changes)) return;
        if (changes.GetArrayLength() is < 1 or > MaxChanges ||
            JsonSerializer.SerializeToUtf8Bytes(changes, AutomationJson.Options).Length > MaxBytes)
            throw Invalid("Use 1..200 rule changes, up to 96 KiB of UTF-8 JSON per batch.");
        var index = 0;
        foreach (var change in changes.EnumerateArray())
        {
            index++;
            try { ValidateChange(change); }
            catch (AutomationException ex) { throw Invalid($"Change {index}: {ex.Message}"); }
        }
    }

    private static void ValidateChange(JsonElement change)
    {
        if (change.ValueKind != JsonValueKind.Object) throw Invalid("Expected a rule change object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in change.EnumerateObject())
        {
            var value = field.Value;
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var valid = field.Name switch
            {
                "op" => text is "add" or "update" or "delete",
                "id" => text is not null && ValidId(text),
                "name" or "rename" => !string.IsNullOrWhiteSpace(text) && text.Length <= 512,
                "mode" => text is "terminal" or "hex",
                "keyword" => !string.IsNullOrWhiteSpace(text) && text.Length <= MaxKeyword,
                "direction" => text is "rx" or "tx" or "both",
                "foreground" or "background" => Colors.Contains(text, StringComparer.OrdinalIgnoreCase) ||
                    (field.Name == "background" && string.Equals(text, "none", StringComparison.OrdinalIgnoreCase)),
                "triggerSequence" => text is { Length: <= 512 } && (text.Length == 0 || !string.IsNullOrWhiteSpace(text)),
                "priority" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                "cooldownSeconds" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds) && seconds is >= 5 and <= 86400,
                _ => Switches.Contains(field.Name) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            };
            if (!valid || !seen.Add(field.Name)) throw Invalid("Invalid, unknown or duplicate field: " + field.Name);
        }

        var op = change.String("op") ?? throw Invalid("Each change needs op: add, update or delete.");
        if (op == "add")
        {
            if (!seen.Contains("mode") || !seen.Contains("keyword") || seen.Contains("id") || seen.Contains("rename"))
                throw Invalid("Add requires mode and keyword. Omit id and rename.");
        }
        else
        {
            if (seen.Contains("id") == seen.Contains("name")) throw Invalid("Select exactly one id or unique name.");
            if (op == "delete" && seen.Count != 2) throw Invalid("Delete only accepts an id or name.");
            if (op == "update" && seen.Count == 2) throw Invalid("Update needs at least one setting or rename.");
        }
    }

    private static bool ValidId(string text) => Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty;
    private static AutomationException Invalid(string message) => new("invalid_argument", message);
}

using System.Text.Json;

namespace SerialMonitor.Core.Automation;

public static class AutomationQuickInput
{
    public const int MaxBytes = 96 * 1024;
    public const int MaxChanges = 200;

    internal static void Validate(string operation, JsonElement args)
    {
        if (args.String("revision") is { } revision && (revision.Length != 64 || !revision.All(char.IsAsciiHexDigit)))
            throw Invalid("Use the revision from quick list.");
        if (args.String("id") is { } id && !ValidId(id)) throw Invalid("Use an id from quick list.");
        if (args.String("group") is { } group && string.IsNullOrWhiteSpace(group)) throw Invalid("Group cannot be blank.");
        if (operation == "command_run" && args.TryGetProperty("id", out _) == args.TryGetProperty("name", out _))
            throw Invalid("Choose one id or unique name from quick list.");
        if (operation != "command_apply") return;
        var changes = args.GetProperty("changes");
        if (changes.GetArrayLength() is < 1 or > MaxChanges ||
            JsonSerializer.SerializeToUtf8Bytes(changes, AutomationJson.Options).Length > MaxBytes)
            throw Invalid("Use 1..200 quick command changes up to 96 KiB.");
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
        if (change.ValueKind != JsonValueKind.Object) throw Invalid("Expected a quick command change object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in change.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.String || !seen.Add(field.Name))
                throw Invalid("Expected a unique string field: " + field.Name);
            var text = field.Value.GetString()!;
            var valid = field.Name switch
            {
                "op" => text is "add" or "update" or "delete",
                "id" => ValidId(text),
                "name" or "rename" => text.Length <= 128 && !string.IsNullOrWhiteSpace(text),
                "group" or "shortcut" => text.Length == 0 || text.Length <= 64 && !string.IsNullOrWhiteSpace(text),
                "txMode" => text is "text" or "hex",
                "command" => text.Length <= 16384 && !string.IsNullOrWhiteSpace(text),
                "lineEnding" => text is "global" or "none" or "cr" or "lf" or "crlf",
                _ => false
            };
            if (!valid) throw Invalid("Unknown or invalid field: " + field.Name);
        }
        var op = change.String("op") ?? throw Invalid("Specify op: add, update or delete.");
        if (op == "add")
        {
            if (!seen.Contains("name") || !seen.Contains("command") || seen.Contains("id") || seen.Contains("rename"))
                throw Invalid("Add requires name, command and txMode. Omit id and rename.");
        }
        else
        {
            if (seen.Contains("name") == seen.Contains("id")) throw Invalid("Choose one id or unique name.");
            if (op == "delete" && seen.Count != 2) throw Invalid("Delete accepts only an id or name.");
            if (op == "update" && seen.Count == 2) throw Invalid("Specify a change to apply.");
        }
        if (seen.Contains("command") != seen.Contains("txMode"))
            throw Invalid("Supply command and txMode together to preserve the intended bytes.");
        if (change.String("txMode") == "hex" && change.String("lineEnding") is not (null or "none"))
            throw Invalid("HEX sends only the supplied bytes. Omit lineEnding or choose none.");
    }

    internal static JsonElement CaptureArguments(AutomationSavedCommand command, JsonElement args)
    {
        command.EnsureReadyToSend();
        var payload = args.EnumerateObject().Where(p => p.Name is not ("id" or "name" or "revision"))
            .ToDictionary(p => p.Name, p => (object)p.Value);
        payload["command"] = command.Command;
        payload["txMode"] = command.TxMode;
        payload["lineEnding"] = command.LineEnding;
        var result = JsonSerializer.SerializeToElement(payload, AutomationJson.Options);
        AutomationArguments.Validate("send_and_capture", result);
        return result;
    }

    private static bool ValidId(string id) => Guid.TryParseExact(id, "D", out var parsed) && parsed != Guid.Empty;
    private static AutomationException Invalid(string message) => new("invalid_argument", message);
}

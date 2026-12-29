using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static class CliRuleInput
{
    private static readonly Dictionary<string, string> Settings = AutomationRuleInput.Settings
        .ToDictionary(JsonNamingPolicy.KebabCaseLower.ConvertName, StringComparer.Ordinal);

    internal static object ChangesSchema()
    {
        var properties = new Dictionary<string, object>
        {
            ["op"] = new { type = "string", @enum = new[] { "add", "update", "delete" } },
            ["id"] = new { type = "string", format = "uuid" },
            ["name"] = new { type = "string", minLength = 1, maxLength = 512 },
            ["rename"] = new { type = "string", minLength = 1, maxLength = 512 },
            ["mode"] = new { type = "string", @enum = new[] { "terminal", "hex" } },
            ["keyword"] = new { type = "string", minLength = 1, maxLength = AutomationRuleInput.MaxKeyword },
            ["direction"] = new { type = "string", @enum = new[] { "rx", "tx", "both" } },
            ["foreground"] = new { type = "string", @enum = AutomationRuleInput.Colors },
            ["background"] = new { type = "string", @enum = AutomationRuleInput.Colors.Append("none") },
            ["priority"] = new { type = "integer", minimum = int.MinValue, maximum = int.MaxValue },
            ["cooldownSeconds"] = new { type = "integer", minimum = 5, maximum = 86400 },
            ["triggerSequence"] = new { type = "string", maxLength = 512, description = "Existing RX sequence. Empty clears the link. Requires manual arming in the GUI." }
        };
        foreach (var field in AutomationRuleInput.Switches) properties[field] = new { type = "boolean" };
        return new
        {
            type = "array", minItems = 1, maxItems = AutomationRuleInput.MaxChanges,
            description = "Max 96 KiB. Add needs mode and keyword. Update/delete by id or unique name once per batch. Update only supplied fields. Regex only in terminal.",
            items = new { type = "object", required = new[] { "op" }, additionalProperties = false, properties }
        };
    }

    public static AutomationRequest Parse(string[] tokens)
    {
        if (tokens.Length == 0) throw new ArgumentException("Choose rule list|test|add|update|enable|disable|delete|apply.");
        var command = tokens[0];
        var read = command is "list" or "test";
        var settings = string.Join(' ', Settings.Keys);
        var fields = command switch
        {
            "list" => "id name mode enabled offset limit",
            "test" => "id name mode sample direction offset limit",
            "add" => "name " + settings,
            "update" => "id name rename " + settings,
            "delete" or "enable" or "disable" => "id name",
            "apply" => "file",
            _ => throw new ArgumentException("Unknown rule command: " + command)
        };
        var flags = CliOptions.Parse("rule " + command, tokens[1..],
            fields + " instance revision" + (read ? "" : " dry-run"));
        if (command == "test" && !flags.ContainsKey("sample"))
            throw new ArgumentException("rule test requires --mode and --sample.");
        var args = new Dictionary<string, object>();
        if (flags.Remove("instance", out var instance)) args["instanceId"] = instance;
        if (flags.Remove("revision", out var revision)) args["revision"] = revision;
        if (flags.Remove("dry-run", out var preview))
        {
            if (preview != "true") throw new ArgumentException("Use --dry-run without a value to preview changes.");
            args["dryRun"] = true;
        }

        if (command == "apply")
        {
            if (!flags.TryGetValue("file", out var path)) throw new ArgumentException("rule apply requires --file.");
            args["changes"] = CliJsonFile.Read(path, "Rule", AutomationRuleInput.MaxBytes);
        }
        else
        {
            var fieldsToSend = read ? args : new Dictionary<string, object>();
            foreach (var (key, value) in flags)
            {
                var field = Settings.GetValueOrDefault(key, key);
                if (AutomationRuleInput.Switches.Contains(field))
                    fieldsToSend[field] = value switch
                    {
                        "true" => true, "false" => false,
                        _ => throw new ArgumentException($"--{key} requires true or false.")
                    };
                else if (field is "offset" or "limit" || AutomationRuleInput.Numbers.Contains(field))
                    fieldsToSend[field] = int.Parse(value, CultureInfo.InvariantCulture);
                else fieldsToSend[field] = value;
            }
            if (!read)
            {
                fieldsToSend["op"] = command is "enable" or "disable" ? "update" : command;
                if (command is "enable" or "disable") fieldsToSend["enabled"] = command == "enable";
                args["changes"] = new[] { fieldsToSend };
            }
        }
        return new(read ? "rule_list" : "rule_apply", JsonSerializer.SerializeToElement(args, AutomationJson.Options));
    }
}

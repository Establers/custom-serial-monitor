using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static class CliQuickInput
{
    public static AutomationRequest Parse(string[] tokens)
    {
        var verb = tokens.FirstOrDefault() ?? "list";
        const string settings = "name text text-file hex ending shortcut group";
        var options = verb switch
        {
            "list" => "id name group mode offset limit",
            "add" => settings + " dry-run",
            "update" => settings + " id rename dry-run",
            "delete" => "id name dry-run",
            "apply" => "file dry-run",
            "run" => "id name port generation request-id duration-ms preview-bytes format",
            _ => throw new ArgumentException("Choose quick list|add|update|delete|apply|run.")
        };
        var flags = CliOptions.Parse("quick " + verb, tokens.Skip(1).ToArray(), "instance revision " + options);
        var args = new Dictionary<string, object?>();
        if (flags.Remove("instance", out var instance)) args["instanceId"] = instance;
        if (flags.Remove("revision", out var revision)) args["revision"] = revision;
        if (flags.Remove("dry-run", out var preview))
        {
            if (preview != "true") throw new ArgumentException("Use --dry-run without a value.");
            args["dryRun"] = true;
        }
        if (verb == "apply")
        {
            if (!flags.TryGetValue("file", out var path)) throw new ArgumentException("quick apply requires --file.");
            args["changes"] = CliJsonFile.Read(path, "Quick command", AutomationQuickInput.MaxBytes);
        }
        else if (verb is "list" or "run")
        {
            foreach (var (key, value) in flags)
            {
                var name = key switch
                {
                    "generation" => "sessionGeneration", "request-id" => "requestId",
                    "duration-ms" => "durationMs", "preview-bytes" => "previewBytes", _ => key
                };
                args[name] = key is "generation" or "duration-ms" or "preview-bytes" or "offset" or "limit"
                    ? long.Parse(value, CultureInfo.InvariantCulture) : value;
            }
        }
        else
        {
            var change = new Dictionary<string, object?> { ["op"] = verb };
            foreach (var key in new[] { "id", "name", "rename", "shortcut", "group" })
                if (flags.TryGetValue(key, out var value)) change[key] = value;
            if (flags.TryGetValue("ending", out var ending)) change["lineEnding"] = ending;
            CliCommandInput.AddArguments(flags, change);
            args["changes"] = new[] { change };
        }
        var operation = verb switch { "list" => "list_commands", "run" => "command_run", _ => "command_apply" };
        return new(operation, JsonSerializer.SerializeToElement(args, AutomationJson.Options));
    }

    internal static object ChangesSchema() => new
    {
        type = "array", minItems = 1, maxItems = AutomationQuickInput.MaxChanges,
        description = "Max 96 KiB. Add needs name, command and txMode. Update/delete by id or unique name once each. Always pair command and txMode. Empty shortcut/group clears it.",
        items = new
        {
            type = "object", additionalProperties = false, required = new[] { "op" },
            properties = new
            {
                op = new { type = "string", @enum = new[] { "add", "update", "delete" } },
                id = new { type = "string", format = "uuid" },
                name = new { type = "string", minLength = 1, maxLength = 128 },
                rename = new { type = "string", minLength = 1, maxLength = 128 },
                group = new { type = "string", maxLength = 64 },
                shortcut = new { type = "string", maxLength = 64 },
                command = new { type = "string", minLength = 1, maxLength = 16384 },
                txMode = new { type = "string", @enum = new[] { "text", "hex" } },
                lineEnding = new { type = "string", @enum = new[] { "global", "none", "cr", "lf", "crlf" },
                    description = "Text defaults to global on add. HEX requires none or omission." }
            }
        }
    };
}

namespace SerialMonitor.Cli;

public static class CliOptions
{
    public static Dictionary<string, string> Parse(string command, string[] flags)
    {
        var fields = command switch
        {
            "help" or "--help" or "-h" or "describe" or "instances" => "",
            "mcp" => "instance tool-content read-only share-port share-generation share-library share-full share-terminal",
            "doctor" or "status" or "ports" or "disconnect" => "instance",
            "reserve" => "instance port generation ttl-seconds wait-ms also",
            "release" or "reservation" => "instance port generation",
            "export" => "instance capture run out",
            "cancel" => "instance request-id",
            "commands" => "instance offset limit id name mode group revision",
            "events" => "instance offset limit mode name port last-minutes snapshot",
            "captures" => "instance offset limit request-id",
            "connect" => "instance port baud",
            "configure" => "instance port baud byte-timeout-ms data-bits parity stop-bits handshake",
            "lines" => "instance port dtr rts rts-toggle generation",
            "mode" => "instance set",
            "send" => "instance generation port text text-file hex ending preview-bytes format request-id",
            "request" or "send-and-capture" => "instance generation port text text-file hex ending preview-bytes format duration-ms request-id",
            "capture" => "instance generation port duration-ms preview-bytes format request-id",
            "read" or "live" => "instance capture offset limit format",
            _ => throw new ArgumentException("Unknown command: " + command)
        };
        return Parse(command, flags, fields);
    }

    internal static Dictionary<string, string> Parse(string command, string[] flags, string fields)
    {
        var allowed = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < flags.Length; i++)
        {
            if (flags[i] == "--json") continue;
            var option = flags[i];
            var equal = option.IndexOf('=');
            var name = equal >= 0 ? option[..equal] : option;
            if (!name.StartsWith("--") || !allowed.Contains(name[2..]))
                throw new ArgumentException("Unsupported option for " + command + ": " + name);
            string value;
            if (name is "--read-only" or "--dry-run" or "--share-library" or "--share-full" or "--share-terminal" or "--enter" && equal < 0) value = "true";
            else if (equal >= 0) value = option[(equal + 1)..];
            else
            {
                if (i + 1 >= flags.Length || flags[i + 1].StartsWith("--"))
                    throw new ArgumentException("Missing value for " + name + ". Use " + name + "=VALUE for a value beginning with --.");
                value = flags[++i];
            }
            if (!result.TryAdd(name[2..], value)) throw new ArgumentException("Duplicate option: " + name);
        }
        return result;
    }
}

using System.Text.Json;

namespace SerialMonitor.Core.Automation;

public static class TerminalProtocol
{
    public const int MaxWaitMs = 15000;
    public const int MaxText = 4096;
    public static readonly IReadOnlyList<string> Keys = Array.AsReadOnly(new[]
    {
        "Enter", "Escape", "Tab", "Backspace", "Up", "Down", "Right", "Left",
        "Home", "End", "PageUp", "PageDown", "Delete", "Space", "Ctrl+C"
    });

    public static bool IsTerminal(string operation) => operation is "terminal_list" or "terminal_read" or "terminal_input";

    public static void Validate(string operation, JsonElement args)
    {
        static AutomationException Invalid(string message) => new("invalid_argument", message);
        var fields = operation switch
        {
            "terminal_list" => "",
            "terminal_read" => "terminalId after waitMs",
            "terminal_input" => "terminalId revision requestId text enter key",
            _ => throw new AutomationException("unknown_operation", "Unsupported terminal operation.")
        };
        if (args.ValueKind != JsonValueKind.Object) throw Invalid("Arguments must be an object.");
        var allowed = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in args.EnumerateObject())
        {
            if (!names.Add(entry.Name) || !allowed.Contains(entry.Name))
                throw Invalid("Unknown or duplicate terminal argument.");
            var valid = entry.Name switch
            {
                "enter" => entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "waitMs" => entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out var wait) &&
                    wait is >= 0 and <= MaxWaitMs,
                _ => entry.Value.ValueKind == JsonValueKind.String
            };
            if (!valid) throw Invalid("Invalid terminal argument type or range.");
        }
        if (operation == "terminal_list") return;
        var id = args.String("terminalId");
        if (id is null || !id.StartsWith("instance-", StringComparison.Ordinal) || !Guid.TryParseExact(id[9..], "N", out _))
            throw Invalid("Use the terminalId returned by terminal list.");
        if (operation == "terminal_read")
        {
            if ((names.Contains("after") || names.Contains("waitMs")) && !Guid.TryParseExact(args.String("after"), "N", out _))
                throw Invalid("Use after with the last revision when waiting for a change.");
            return;
        }

        if (!Guid.TryParseExact(args.String("revision"), "N", out _))
            throw Invalid("Read the current terminal revision before input.");
        if (args.String("requestId") is not { Length: >= 1 and <= 80 } request ||
            request.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw Invalid("Choose a unique requestId of 1..80 letters, digits, periods, underscores or hyphens.");
        if (names.Contains("key"))
        {
            if (names.Contains("text") || names.Contains("enter") || !Keys.Contains(args.String("key")))
                throw Invalid("Choose one supported key, or text with optional enter.");
        }
        else if (args.String("text") is not { Length: > 0 and <= MaxText } text ||
            text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw Invalid("Send one line of 1..4096 characters without control characters.");
    }

    public static string Encode(JsonElement args, bool applicationCursor)
    {
        Validate("terminal_input", args);
        if (args.String("text") is { } text)
            return args.TryGetProperty("enter", out var submit) && submit.GetBoolean() ? text + "\r" : text;
        var cursor = applicationCursor ? "\x1bO" : "\x1b[";
        return args.String("key") switch
        {
            "Enter" => "\r", "Escape" => "\x1b", "Tab" => "\t", "Backspace" => "\x7f",
            "Space" => " ", "Ctrl+C" => "\x03", "Delete" => "\x1b[3~",
            "PageUp" => "\x1b[5~", "PageDown" => "\x1b[6~",
            "Up" => cursor + "A", "Down" => cursor + "B", "Right" => cursor + "C",
            "Left" => cursor + "D", "Home" => cursor + "H", "End" => cursor + "F",
            _ => throw new AutomationException("invalid_argument", "Unsupported key.")
        };
    }
}

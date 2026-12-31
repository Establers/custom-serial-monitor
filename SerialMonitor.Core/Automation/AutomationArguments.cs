using System.Text.Json;

namespace SerialMonitor.Core.Automation;

// Validate at both public boundaries, before selecting a GUI or reserving TX.
// In particular, a misspelled port/txMode must never fall back to an unsafe default.
public static class AutomationArguments
{
    public static bool IsLibraryOperation(string operation) => operation is
        "list_commands" or "command_apply" or "command_run" or "rule_list" or "rule_apply" or "event_stats";

    public static bool SupportsConnectionScope(string operation) => IsLibraryOperation(operation) ||
        operation is "configure" or "disconnect" or "set_mode" or "get_control_lines" or
            "sequence_list" or "sequence_get" or "sequence_save" or "sequence_delete" or
            "sequence_cancel" or "sequence_status" or "read_live" or "cancel_capture" or "report";

    public static void Validate(string operation, JsonElement args, bool allowReadScope = false)
    {
        if (TerminalProtocol.IsTerminal(operation))
        {
            TerminalProtocol.Validate(operation, args);
            return;
        }
        if ((DeviceReservations.Protects(operation) || DeviceReservations.Manages(operation)) &&
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty("reservationId", out var reservation) &&
            (reservation.ValueKind != JsonValueKind.String || !Guid.TryParseExact(reservation.GetString(), "N", out _)))
            Invalid("Use the reservationId returned by reserve.");
        if (operation is "modbus_build" or "modbus_decode" or "modbus_read" or "modbus_write")
        {
            AutomationModbus.Validate(operation, args);
            return;
        }
        var fields = operation switch
        {
            "reserve_device" => "instanceId port sessionGeneration reservationId ttlSeconds waitMs additionalPorts",
            "release_device" => "instanceId port sessionGeneration reservationId",
            "reservation_status" => "instanceId port sessionGeneration",
            "capabilities" => "summary",
            "list_instances" => "",
            "status" when allowReadScope => "instanceId port sessionGeneration",
            "doctor" or "status" or "ports" or "disconnect" => "instanceId",
            "report" => "instanceId captureId runId",
            "cancel_capture" => "instanceId requestId",
            "get_control_lines" => "instanceId port",
            "set_control_line" => "instanceId port line enabled sessionGeneration",
            "sequence_list" => "instanceId offset limit",
            "list_commands" => "instanceId id name group mode offset limit revision",
            "command_apply" => "instanceId changes dryRun revision",
            "command_run" => "instanceId id name revision port sessionGeneration requestId durationMs format previewBytes",
            "event_stats" => "instanceId port name mode lastMinutes offset limit snapshotId",
            "rule_list" => "instanceId mode id name enabled offset limit revision sample direction",
            "rule_apply" => "instanceId changes dryRun revision",
            "list_captures" when allowReadScope => "instanceId offset limit requestId port sessionGeneration",
            "list_captures" => "instanceId offset limit requestId",
            "connect" => "instanceId port baudRate",
            "configure" => "instanceId port baudRate byteTimeoutMs dataBits parity stopBits handshake",
            "set_mode" => "instanceId mode",
            "sequence_get" or "sequence_delete" => "instanceId name",
            "sequence_save" => "instanceId sequence overwrite",
            "sequence_start" => "instanceId name port sessionGeneration",
            "sequence_status" or "sequence_cancel" => "instanceId runId",
            "send" => "instanceId sessionGeneration command txMode lineEnding port previewBytes format requestId",
            "send_and_capture" => "instanceId sessionGeneration command txMode lineEnding port previewBytes format durationMs requestId",
            "capture_rx" => "instanceId sessionGeneration port previewBytes format durationMs requestId",
            "read_capture" when allowReadScope => "instanceId captureId offset limit format port sessionGeneration",
            "read_capture" or "read_live" => "instanceId captureId offset limit format",
            _ => throw new AutomationException("unknown_operation", "Unknown operation: " + operation)
        };
        if (DeviceReservations.Protects(operation)) fields += " reservationId";
        if (allowReadScope && SupportsConnectionScope(operation)) fields += " port sessionGeneration";
        if (allowReadScope && operation == "connect") fields += " sessionGeneration";
        if (args.ValueKind != JsonValueKind.Object) Invalid("arguments must be an object.");
        var allowed = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in args.EnumerateObject())
        {
            if (!allowed.Contains(field.Name) || !seen.Add(field.Name))
                Invalid("Unknown or duplicate argument: " + field.Name);
            var valid = field.Name switch
            {
                "sequence" => field.Value.ValueKind == JsonValueKind.Object,
                "additionalPorts" => field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() is >= 1 and <= 7 &&
                    field.Value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && v.GetString()!.Length is > 0 and <= 128),
                "changes" => field.Value.ValueKind == JsonValueKind.Array,
                "overwrite" or "enabled" or "summary" or "dryRun" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "sessionGeneration" => field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt64(out var generation) &&
                    (generation > 0 || generation == 0 && (operation == "connect" || DeviceReservations.Manages(operation))),
                "baudRate" or "byteTimeoutMs" or "dataBits" or "offset" or "limit" or "previewBytes" or "durationMs" or "lastMinutes" or "ttlSeconds" or "waitMs" =>
                    field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out _),
                _ => field.Value.ValueKind == JsonValueKind.String
            };
            if (!valid) Invalid("Invalid type for argument: " + field.Name);
            if (field.Value.ValueKind == JsonValueKind.String)
            {
                var value = field.Value.GetString()!;
                var max = field.Name switch
                {
                    "command" => 16384,
                    "sample" => AutomationRuleInput.MaxKeyword,
                    "name" when operation is "rule_list" or "event_stats" => 512,
                    "group" => 64,
                    _ => 128
                };
                if (value.Length == 0 || value.Length > max ||
                    (field.Name is "instanceId" or "port" or "name" or "runId" or "captureId" or "requestId" && string.IsNullOrWhiteSpace(value)))
                    Invalid(field.Name + " must contain 1.." + max + " characters.");
            }
        }
        if (allowReadScope && operation is ("status" or "list_captures" or "read_capture") &&
            seen.Contains("port") != seen.Contains("sessionGeneration"))
            Invalid("A scoped read requires both port and sessionGeneration.");
        if (allowReadScope && SupportsConnectionScope(operation) && operation != "command_run" &&
            (seen.Contains("sessionGeneration") || seen.Contains("port") && operation is not ("event_stats" or "configure" or "get_control_lines")) &&
            !(seen.Contains("instanceId") && seen.Contains("port") && seen.Contains("sessionGeneration")))
            Invalid("A shared request requires instanceId, port and sessionGeneration.");
        if (operation == "report" && seen.Contains("runId") == seen.Contains("captureId"))
            Invalid("Choose exactly one runId or captureId.");
        string[] required = operation switch
        {
            "release_device" => ["port", "reservationId"],
            "reserve_device" or "reservation_status" or "connect" => ["port"], "set_mode" => ["mode"],
            "set_control_line" => ["line", "enabled"],
            "sequence_get" or "sequence_delete" or "sequence_start" => ["name"],
            "sequence_save" => ["sequence"], "sequence_cancel" => ["runId"],
            "rule_apply" or "command_apply" => ["changes"],
            "command_run" => ["revision", "port", "sessionGeneration", "requestId"],
            "send" or "send_and_capture" => ["command"], "read_capture" or "read_live" => ["captureId"], _ => []
        };
        foreach (var field in required)
            if (!seen.Contains(field)) Invalid(field + " is required.");
        CheckChoice(args, "txMode", "text", "hex");
        CheckChoice(args, "format", "text", "hex");
        CheckChoice(args, "mode", "terminal", "hex");
        CheckChoice(args, "lineEnding", "none", "cr", "lf", "crlf");
        CheckChoice(args, "line", "dtr", "rts", "rts_toggle");
        CheckChoice(args, "parity", AutomationSerialConfiguration.ParityValues);
        CheckChoice(args, "stopBits", AutomationSerialConfiguration.StopBitsValues);
        CheckChoice(args, "handshake", AutomationSerialConfiguration.HandshakeValues);
        CheckRange(args, "ttlSeconds", 1, 3600);
        CheckRange(args, "waitMs", 0, 60000);
        if (operation == "reserve_device" && seen.Contains("reservationId") && (seen.Contains("additionalPorts") || seen.Contains("waitMs")))
            Invalid("Renew the original port group without additionalPorts or waitMs.");
        CheckRange(args, "dataBits", 5, 8);
        CheckRange(args, "baudRate", 1, 10000000);
        CheckRange(args, "byteTimeoutMs", 1, 5000);
        CheckRange(args, "durationMs", 0, 60000);
        CheckRange(args, "previewBytes", 4, 65536);
        CheckRange(args, "offset", 0, int.MaxValue);
        var countLimit = operation is "sequence_list" or "list_commands" or "list_captures" or "rule_list" or "event_stats";
        CheckRange(args, "limit", countLimit ? 1 : 4, countLimit ? 100 : 65536);
        if (operation is "rule_apply" or "rule_list") AutomationRuleInput.Validate(args);
        if (operation is "command_apply" or "command_run" or "list_commands") AutomationQuickInput.Validate(operation, args);
        if (operation == "event_stats")
        {
            CheckRange(args, "lastMinutes", 1, 1440);
            if (args.String("snapshotId") is { } snapshot && !Guid.TryParseExact(snapshot, "N", out _))
                Invalid("Use the snapshotId returned by event stats.");
        }
    }

    public static void CheckSession(JsonElement args, long generation)
    {
        if (args.TryGetProperty("sessionGeneration", out var expected) && expected.GetInt64() != generation)
            throw new AutomationException("session_mismatch", "The serial session changed. Inspect status before sending.");
    }

    private static void CheckChoice(JsonElement args, string field, params string[] choices)
    {
        if (args.TryGetProperty(field, out var value) && !choices.Contains(value.GetString()))
            Invalid("Invalid " + field + ". Expected " + string.Join(", ", choices) + ".");
    }

    private static void CheckRange(JsonElement args, string field, int min, int max)
    {
        if (args.TryGetProperty(field, out var value) && (value.GetInt32() < min || value.GetInt32() > max))
            Invalid(field + " must be between " + min + " and " + max + ".");
    }

    private static void Invalid(string message) => throw new AutomationException("invalid_argument", message);
}

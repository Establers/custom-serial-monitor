using System.Text.Json;
using System.Text.Json.Nodes;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

// --instance by itself is a convenience default, never an authorization boundary.
// A standard share is pinned to one connection. Explicit full control is
// pinned to the tab and requires the client to pin each connection separately.
public sealed record SharedSerialSession(string InstanceId, string Port, long Generation, bool IncludeLibrary = false,
    bool FullControl = false, bool TerminalOnly = false)
{
    public static SharedSerialSession? Parse(IReadOnlyDictionary<string, string> options)
    {
        var library = options.TryGetValue("share-library", out var value);
        if (options.TryGetValue("share-terminal", out var terminal))
        {
            if (terminal != "true" || library || options.ContainsKey("share-full") || options.ContainsKey("share-port") ||
                options.ContainsKey("share-generation") || !options.TryGetValue("instance", out var target) ||
                !target.StartsWith("instance-", StringComparison.Ordinal) || !Guid.TryParseExact(target[9..], "N", out _))
                throw new ArgumentException("Use --share-terminal only with a pinned terminal --instance.");
            return new(target, "", 0, TerminalOnly: true);
        }
        if (options.TryGetValue("share-full", out var full))
        {
            if (full != "true" || library || options.ContainsKey("read-only") || options.ContainsKey("share-generation") ||
                options.ContainsKey("share-port") || !options.TryGetValue("instance", out var tab) || string.IsNullOrWhiteSpace(tab))
                throw new ArgumentException("Use --share-full only with a pinned --instance, without other scope flags.");
            return new(tab, "", 0, true, true);
        }
        if (library && value != "true") throw new ArgumentException("Use --share-library without a value.");
        if (!library && !options.ContainsKey("share-generation") && !options.ContainsKey("share-port")) return null;
        if (!options.TryGetValue("instance", out var id) || string.IsNullOrWhiteSpace(id) ||
            !options.TryGetValue("share-port", out var port) || string.IsNullOrWhiteSpace(port) ||
            !options.TryGetValue("share-generation", out var text) || !long.TryParse(text, out var generation) || generation < 1)
            throw new ArgumentException("A share requires --instance, --share-port and a positive --share-generation.");
        return new(id, port, generation, library);
    }

    internal bool Allowed(string operation) => TerminalOnly ?
        operation == "capabilities" || TerminalProtocol.IsTerminal(operation) : operation is
        "capabilities" or "doctor" or "list_instances" or "status" or "list_captures" or "read_capture" or
        "capture_rx" or "send_and_capture" || (IncludeLibrary && AutomationArguments.IsLibraryOperation(operation)) ||
        FullControl && operation is ("reserve_device" or "reservation_status" or "release_device" or "ports" or "get_control_lines" or "connect" or "disconnect" or "configure" or
            "set_control_line" or "set_mode" or "send" or "read_live" or "cancel_capture" or "report" or
            "sequence_list" or "sequence_get" or "sequence_save" or "sequence_delete" or "sequence_start" or
            "sequence_status" or "sequence_cancel" or "modbus_build" or "modbus_decode" or "modbus_read" or "modbus_write");

    private static bool Discovery(string operation) => operation is
        "capabilities" or "doctor" or "list_instances" or "status" or "ports" or "modbus_build" or "modbus_decode";

    internal bool RequiresTarget(string operation) =>
        FullControl ? !Discovery(operation) : operation is "send_and_capture" or "capture_rx" || AutomationArguments.IsLibraryOperation(operation);

    internal bool ExposesFeature(string feature) => !TerminalOnly && (FullControl || feature is
        "terminal-and-hex" or "bounded-rx-capture" or "capture-recovery" or "session-guard" or "busy-reason" or "serial-tabs" ||
        IncludeLibrary && feature is ("log-rules" or "quick-commands" or "event-stats" or "ssh-library"));

    internal object StatusArguments => FullControl ? new { InstanceId } : new { InstanceId, Port, sessionGeneration = Generation };

    // Filter the shared wire result before generating both MCP representations.
    // Keep error codes, request IDs, TX outcome and RX bytes intact. Exceptions
    // and local capture filenames can otherwise disclose Windows paths.
    internal AutomationResponse RemoteReply(AutomationResponse response, string operation, bool readOnly)
    {
        const string detail = "Check Serial Monitor on Windows for details. Do not retry uncertain TX.";
        if (response.Error is { } error)
        {
            // Keep Windows paths out of both representations. A refused command
            // never reached TX, so an uncertain-delivery warning would mislead.
            var message = TerminalOnly ? error.Code switch
            {
                "permission_denied" => "Terminal access was denied. Do not retry the request.",
                "approval_timeout" => "Terminal approval expired. Nothing was sent.",
                "terminal_changed" => "The terminal changed. Read the new screen before deciding.",
                _ => "Check the shared terminal in Windows. Never repeat uncertain input automatically."
            } : operation == "command_run" && error.Code == "command_requires_input"
                ? AutomationSavedCommand.InputRequiredMessage : detail;
            response = response with { Error = error with { Message = message } };
        }
        if (response.Data.ValueKind != JsonValueKind.Object || JsonObject.Create(response.Data) is not { } data)
            return response;
        if (operation == "status")
        {
            data["readOnly"] = readOnly;
            data["shareLibrary"] = IncludeLibrary;
            data["fullControl"] = FullControl;
        }
        if (data["lastError"] is not null) data["lastError"] = detail;
        if (data["gui"] is JsonObject gui && gui["lastError"] is not null) gui["lastError"] = detail;
        var state = data["gui"] as JsonObject ?? data;
        if (state["supportedFeatures"] is JsonArray features)
            for (var i = features.Count - 1; i >= 0; i--)
                if (features[i] is not JsonValue name || !ExposesFeature(name.GetValue<string>()))
                    features.RemoveAt(i);
        Redact(data);
        return response with { Data = JsonSerializer.SerializeToElement(data, AutomationJson.Options) };

        // Reports and sequence cancellations embed captures and step errors.
        static void Redact(JsonNode? node)
        {
            if (node is JsonArray array)
                foreach (var element in array) Redact(element);
            if (node is not JsonObject obj) return;
            obj.Remove("rawFile");
            obj.Remove("textFile");
            if (obj["controlError"] is JsonObject control) control["message"] = detail;
            if (obj["error"] is JsonValue) obj["error"] = detail;
            foreach (var field in obj) Redact(field.Value);
        }
    }

    internal JsonElement Bind(string operation, JsonElement args)
    {
        if (TerminalOnly)
        {
            if (!Allowed(operation) || operation is "terminal_read" or "terminal_input" && args.String("terminalId") != InstanceId)
                throw new AutomationException("permission_denied", "Only the explicitly shared terminal is available.");
            return args;
        }
        if (!Allowed(operation) || args.String("instanceId", InstanceId) != InstanceId)
            throw new AutomationException("permission_denied", "This SSH share only allows the selected serial tab.");
        if (Discovery(operation)) return operation == "status" ? JsonSerializer.SerializeToElement(StatusArguments, AutomationJson.Options) : args;
        if (!FullControl && (args.String("port", Port) != Port ||
            args.TryGetProperty("sessionGeneration", out var requested) && requested.GetInt64() != Generation))
            throw new AutomationException("session_mismatch", "The shared port or connection does not match.");
        if (RequiresTarget(operation))
        {
            // The launcher may have looked up status over a different SSH worker.
            // Never fill in a missing caller target with the currently shared board.
            if (!args.TryGetProperty("instanceId", out _) || !args.TryGetProperty("sessionGeneration", out _))
                throw new AutomationException("session_mismatch", "Supply instanceId and sessionGeneration from status. Update the Linux CLI command from the sharing panel.");
            if ((FullControl || AutomationArguments.IsLibraryOperation(operation)) && !args.TryGetProperty("port", out _))
                throw new AutomationException("session_mismatch", "Supply the selected port from status.");
            if (operation is "send" or "send_and_capture" or "capture_rx" or "command_run" or "modbus_read" or "modbus_write" or "cancel_capture" &&
                !args.TryGetProperty("requestId", out _))
                throw new AutomationException("invalid_argument", "Supply a unique requestId for every SSH capture.");
        }
        if (FullControl) return args;
        var bound = args.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        bound["port"] = Port;
        bound["sessionGeneration"] = Generation;
        bound["instanceId"] = InstanceId;
        return JsonSerializer.SerializeToElement(bound);
    }
}

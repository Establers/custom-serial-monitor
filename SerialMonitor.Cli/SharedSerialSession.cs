using System.Text.Json;
using System.Text.Json.Nodes;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

// --instance by itself is a convenience default, never an authorization boundary.
// An SSH share is bound to one open connection for the lifetime of the worker.
public sealed record SharedSerialSession(string InstanceId, string Port, long Generation)
{
    public static SharedSerialSession? Parse(IReadOnlyDictionary<string, string> options)
    {
        if (!options.ContainsKey("share-generation") && !options.ContainsKey("share-port")) return null;
        if (!options.TryGetValue("instance", out var id) || string.IsNullOrWhiteSpace(id) ||
            !options.TryGetValue("share-port", out var port) || string.IsNullOrWhiteSpace(port) ||
            !options.TryGetValue("share-generation", out var text) || !long.TryParse(text, out var generation) || generation < 1)
            throw new ArgumentException("A share requires --instance, --share-port and a positive --share-generation.");
        return new(id, port, generation);
    }

    internal static bool Allowed(string operation) => operation is
        "capabilities" or "doctor" or "list_instances" or "status" or "list_captures" or "read_capture" or
        "capture_rx" or "send_and_capture";

    internal object StatusArguments => new { InstanceId, Port, sessionGeneration = Generation };

    // Filter the shared wire result before generating both MCP representations.
    // Keep error codes, request IDs, TX outcome and RX bytes intact. Exceptions
    // and local capture filenames can otherwise disclose Windows paths.
    internal static AutomationResponse RemoteReply(AutomationResponse response)
    {
        const string detail = "Check Serial Monitor on Windows for details. Do not retry uncertain TX.";
        if (response.Error is { } error)
            response = response with { Error = error with { Message = detail } };
        if (response.Data.ValueKind != JsonValueKind.Object || JsonObject.Create(response.Data) is not { } data)
            return response;
        if (data["lastError"] is not null) data["lastError"] = detail;
        if (data["gui"] is JsonObject gui && gui["lastError"] is not null) gui["lastError"] = detail;
        if (data["controlError"] is JsonObject control) control["message"] = detail;
        if (data["capture"] is JsonObject capture)
        {
            capture.Remove("rawFile");
            capture.Remove("textFile");
            if (capture["error"] is not null) capture["error"] = detail;
        }
        return response with { Data = JsonSerializer.SerializeToElement(data, AutomationJson.Options) };
    }

    internal JsonElement Bind(string operation, JsonElement args)
    {
        if (!Allowed(operation) || args.String("instanceId", InstanceId) != InstanceId)
            throw new AutomationException("permission_denied", "This SSH share only allows the selected serial tab.");
        if (operation is "capabilities" or "doctor" or "list_instances") return args;
        if (args.String("port", Port) != Port ||
            args.TryGetProperty("sessionGeneration", out var requested) && requested.GetInt64() != Generation)
            throw new AutomationException("session_mismatch", "The shared port or connection does not match.");
        if (operation is "send_and_capture" or "capture_rx")
        {
            // The launcher may have looked up status over a different SSH worker.
            // Never fill in a missing caller target with the currently shared board.
            if (!args.TryGetProperty("instanceId", out _) || !args.TryGetProperty("sessionGeneration", out _))
                throw new AutomationException("session_mismatch", "Supply instanceId and sessionGeneration from status. Update the Linux CLI command from the sharing panel.");
            if (!args.TryGetProperty("requestId", out _))
                throw new AutomationException("invalid_argument", "Supply a unique requestId for every SSH capture.");
        }
        var bound = args.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        bound["port"] = Port;
        bound["sessionGeneration"] = Generation;
        bound["instanceId"] = InstanceId;
        return JsonSerializer.SerializeToElement(bound);
    }
}

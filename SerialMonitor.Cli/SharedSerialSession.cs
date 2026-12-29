using System.Text.Json;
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

    internal JsonElement Bind(string operation, JsonElement args)
    {
        if (!Allowed(operation) || args.String("instanceId", InstanceId) != InstanceId)
            throw new AutomationException("permission_denied", "This SSH share only allows the selected serial tab.");
        if (operation is not ("send_and_capture" or "capture_rx")) return args;
        if (args.String("port", Port) != Port ||
            args.TryGetProperty("sessionGeneration", out var requested) && requested.GetInt64() != Generation)
            throw new AutomationException("session_mismatch", "The shared port or connection does not match.");
        if (!args.TryGetProperty("requestId", out _))
            throw new AutomationException("invalid_argument", "Supply a unique requestId for every SSH capture.");
        var bound = args.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        bound["port"] = Port;
        bound["sessionGeneration"] = Generation;
        bound["instanceId"] = InstanceId;
        return JsonSerializer.SerializeToElement(bound);
    }
}

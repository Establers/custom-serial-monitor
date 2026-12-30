using System.Text.Json;

namespace SerialMonitor.Core.Automation;

// ByteTimeoutMs controls host-side HEX grouping. It is deliberately independent
// of baud rate: driver buffering and Windows scheduling need measured slack.
public sealed record AutomationSerialConfiguration(int? BaudRate, int? ByteTimeoutMs,
    int? DataBits = null, string? Parity = null, string? StopBits = null, string? Handshake = null)
{
    public static readonly string[] ParityValues = ["none", "odd", "even", "mark", "space"];
    public static readonly string[] StopBitsValues = ["1", "1.5", "2"];
    public static readonly string[] HandshakeValues = ["none", "xon", "rts", "dtr", "rtsxon", "dtrxon", "dtrrts", "dtrrtsxon"];
    public const int MinBaudRate = 1;
    public const int MaxBaudRate = 10_000_000;
    public const int MinByteTimeoutMs = 1;
    public const int MaxByteTimeoutMs = 5000;

    public static AutomationSerialConfiguration Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw Invalid("configure requires an object containing at least one serial setting.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (property.Name is not ("baudRate" or "byteTimeoutMs" or "dataBits" or "parity" or "stopBits" or "handshake" or "port" or "instanceId" or "sessionGeneration" or "reservationId") || !names.Add(property.Name))
                throw Invalid("Unknown, misspelled or duplicate configure property: " + property.Name);
            if (property.Name == "reservationId" && (property.Value.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(property.Value.GetString(), "N", out _)))
                throw Invalid("Use the reservationId returned by reserve.");
            if (property.Name == "sessionGeneration" && (property.Value.ValueKind != JsonValueKind.Number ||
                !property.Value.TryGetInt64(out var generation) || generation <= 0))
                throw Invalid("Use a positive sessionGeneration.");
            if (property.Name is "port" or "instanceId" &&
                (property.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.Value.GetString())))
                throw Invalid(property.Name + " must be a nonempty string.");
        }

        var baud = ReadInteger(arguments, "baudRate", MinBaudRate, MaxBaudRate);
        var timeout = ReadInteger(arguments, "byteTimeoutMs", MinByteTimeoutMs, MaxByteTimeoutMs);
        var data = ReadInteger(arguments, "dataBits", 5, 8);
        var parity = ReadChoice(arguments, "parity", ParityValues);
        var stop = ReadChoice(arguments, "stopBits", StopBitsValues);
        var handshake = ReadChoice(arguments, "handshake", HandshakeValues);
        if (baud is null && timeout is null && data is null && parity is null && stop is null && handshake is null)
            throw Invalid("Specify at least one serial setting.");
        return new(baud, timeout, data, parity, stop, handshake);
    }

    private static int? ReadInteger(JsonElement arguments, string name, int minimum, int maximum)
    {
        if (!arguments.TryGetProperty(name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < minimum || value > maximum)
            throw Invalid($"{name} must be an integer between {minimum} and {maximum}.");
        return value;
    }

    private static AutomationException Invalid(string message) => new("invalid_argument", message);

    private static string? ReadChoice(JsonElement arguments, string name, string[] choices)
    {
        if (!arguments.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String || !choices.Contains(value.GetString()))
            throw Invalid(name + " must be one of: " + string.Join(", ", choices));
        return value.GetString();
    }
}

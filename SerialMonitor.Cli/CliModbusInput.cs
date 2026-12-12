using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

public static partial class CliModbusInput
{
    public static AutomationRequest Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("build" or "decode" or "read" or "write"))
            throw new ArgumentException("Choose modbus build|decode|read|write.");
        var operation = "modbus_" + args[0];
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--json") continue;
            var pair = args[i].Split('=', 2);
            var flag = pair[0];
            if (pair.Length == 1 && (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException("Missing value for " + flag + ".");
            var value = pair.Length == 2 ? pair[1] : args[++i];
            var name = flag switch
            {
                "--unit" => "unitId", "--instance" => "instanceId", "--request-id" => "requestId",
                "--generation" => "sessionGeneration", "--duration-ms" => "durationMs", "--local-echo" => "localEcho",
                "--request-hex" => "requestHex", "--response-hex" => "responseHex",
                "--function" or "--address" or "--quantity" or "--value" or "--values" or "--port" or "--confirm" => flag[2..],
                _ => throw new ArgumentException("Unknown Modbus option: " + flag)
            };
            object typed = name switch
            {
                "unitId" or "function" or "address" or "quantity" or "value" or "durationMs" or "sessionGeneration" => Number(flag, value),
                "values" => value.Split(',', StringSplitOptions.TrimEntries).Select(v => Number(flag, v)).ToArray(),
                "confirm" or "localEcho" => value switch
                {
                    "true" => true, "false" => false,
                    _ => throw new ArgumentException(flag + " must be true or false.")
                },
                _ => value
            };
            if (!fields.TryAdd(name, typed)) throw new ArgumentException("Duplicate Modbus option: " + flag);
        }
        var arguments = JsonSerializer.SerializeToElement(fields);
        try { AutomationModbus.Validate(operation, arguments); }
        catch (AutomationException ex) { throw new ArgumentException(ex.Message, ex); }
        return new(operation, arguments);
    }

    private static long Number(string flag, string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            ? result : throw new ArgumentException(flag + " requires unsigned decimal integers.");
}

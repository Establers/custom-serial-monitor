namespace SerialMonitor.Cli;

public static partial class CliModbusInput
{
    public static object Tool(string name, string operation, bool shared = false)
    {
        var description = operation switch
        {
            "modbus_build" => "Build a unicast Modbus RTU request offline. Inspect unitId, function, zero-based range, values, hex and low-byte-first crcHex before TX.",
            "modbus_decode" => "Offline only. Check one complete RTU response against the original CRC-bearing request. Reports exceptions and rejects ambiguous echoes or extra bytes.",
            "modbus_read" => "Send one Modbus RTU read via the connected GUI. Returns verified bits or unsigned words in address order plus the raw capture. Use a quiet bus.",
            "modbus_write" => "Send one Modbus RTU write via the connected GUI after explicit confirmation. Check modbus_build first. An acknowledgement does not verify device state. Never automatically retry an uncertain write.",
            _ => throw new ArgumentException("Unknown Modbus operation: " + operation)
        };
        var properties = new Dictionary<string, object>();
        var required = new List<string>();
        var inputSchema = new Dictionary<string, object>
        {
            ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false
        };
        if (operation == "modbus_decode")
        {
            required.AddRange(["requestHex", "responseHex"]);
            properties["requestHex"] = new { type = "string", minLength = 16, maxLength = 1024, description = "Complete request with CRC. Hex pairs, optional spaces." };
            properties["responseHex"] = new { type = "string", minLength = 2, maxLength = 2048, description = "All received hex bytes including CRC. If localEcho=true include the request echo first." };
        }
        else
        {
            int[] functions = operation switch
            {
                "modbus_read" => [1, 2, 3, 4], "modbus_write" => [5, 6, 15, 16], _ => [1, 2, 3, 4, 5, 6, 15, 16]
            };
            required.AddRange(["unitId", "function", "address"]);
            properties["unitId"] = new { type = "integer", minimum = 1, maximum = 247, description = "Unicast device ID." };
            properties["function"] = new { type = "integer", @enum = functions, description = "Decimal function code. FC1/2 coils/discrete inputs, FC3/4 holding/input registers, FC5/6 single coil/register, FC15/16 multiple coils/registers." };
            properties["address"] = new { type = "integer", minimum = 0, maximum = 65535, description = "Zero-based wire start address. The last address must fit in 16 bits." };
            if (operation != "modbus_write")
                properties["quantity"] = new { type = "integer", minimum = 1, maximum = 2000, description = "FC1/2 up to 2000 bits, FC3/4 up to 125 registers." };
            if (operation == "modbus_read") required.Add("quantity");
            if (operation != "modbus_read")
            {
                properties["value"] = new { type = "integer", minimum = 0, maximum = 65535, description = "FC5 coil 0/1 or FC6 unsigned 16-bit word." };
                properties["values"] = new
                {
                    type = "array", minItems = 1, maxItems = 1968, items = new { type = "integer", minimum = 0, maximum = 65535 },
                    description = "FC15 up to 1968 coil bits (0/1) or FC16 up to 123 unsigned words in address order."
                };
            }
            inputSchema["oneOf"] = functions.Select(function => PayloadSchema(function, operation)).ToArray();
        }

        if (operation != "modbus_build")
            properties["localEcho"] = new { type = "boolean", description = "True requires exactly one byte-identical request echo before the response. False expects only a response. Required for live FC5/6. Omitted FC5/6 echoes are ambiguous offline." };
        if (operation is "modbus_read" or "modbus_write")
        {
            required.Add("port");
            if (shared) required.AddRange(["instanceId", "sessionGeneration", "requestId"]);
            properties["port"] = Identifier("Exact connected GUI port, e.g. COM7.");
            properties["reservationId"] = Identifier("ID from reserve.");
            properties["instanceId"] = Identifier("Pin the target serial tab ID from serial_list_instances.");
            properties["sessionGeneration"] = new { type = "integer", minimum = 1, description = "Expected session generation from GUI status." };
            properties["requestId"] = Identifier("Unique capture correlation ID. Check retained captures if a reply is lost.");
            properties["durationMs"] = new { type = "integer", minimum = 1, maximum = 60000, @default = 2000, description = "Capture all RX for this many milliseconds after TX." };
        }
        if (operation == "modbus_write")
        {
            required.Add("confirm");
            properties["confirm"] = new { type = "boolean", @enum = new[] { true }, description = "True only after authorization for this device, range and values." };
        }
        return new { name, description, inputSchema };
    }

    private static object Identifier(string description) => new { type = "string", minLength = 1, maxLength = 128, description };

    private static object PayloadSchema(int function, string operation)
    {
        var field = function switch { <= 4 => "quantity", 5 or 6 => "value", _ => "values" };
        var properties = new Dictionary<string, object>
        {
            ["function"] = new { @enum = new[] { function } },
            [field] = function switch
            {
                <= 4 => new { maximum = function <= 2 ? 2000 : 125 },
                5 or 6 => new { maximum = function == 5 ? 1 : 65535 },
                _ => new { maxItems = function == 15 ? 1968 : 123, items = new { maximum = function == 15 ? 1 : 65535 } }
            }
        };
        foreach (var other in new[] { "quantity", "value", "values" })
            if (other != field) properties[other] = false;
        string[] required = operation == "modbus_write" && function is 5 or 6 ? [field, "localEcho"] : [field];
        return new { properties, required };
    }
}

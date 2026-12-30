using System.Buffers.Binary;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Automation;

// All entry points, including offline decoding of a supplied request, must
// describe one of the same bounded, unicast transactions.
internal sealed record AutomationModbusRequest(byte[] Packet, ModbusReadRequest? Read, ushort[]? Values)
{
    internal const int MaxRxBytes = 2 * ModbusRtuFrame.MaximumBytes;
    internal bool? LocalEcho { get; private init; }
    internal byte[]? Response { get; private init; }
    internal string Hex => Convert.ToHexString(Packet);
    internal byte Function => Packet[1];

    internal object Describe()
    {
        var address = Word(Packet, 2);
        var quantity = Read?.Quantity ?? Values!.Length;
        return new
        {
            unitId = Packet[0], function = Function, functionName = ModbusRtuFrame.FunctionName(Function),
            address, quantity, endAddress = address + quantity - 1, values = Values,
            hex = Hex, crcHex = Convert.ToHexString(Packet.AsSpan(^2)), localEcho = LocalEcho
        };
    }

    internal static AutomationModbusRequest Parse(string operation, JsonElement args)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object) throw Invalid("arguments must be an object.");
            var request = operation switch
            {
                "modbus_decode" => FromFrames(args),
                "modbus_build" or "modbus_read" or "modbus_write" => FromFields(operation, args),
                _ => throw new AutomationException("unknown_operation", "Unknown Modbus operation: " + operation)
            };
            if (args.TryGetProperty("localEcho", out var echo))
            {
                if (echo.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Invalid("localEcho must be a boolean.");
                request = request with { LocalEcho = echo.GetBoolean() };
            }
            if (operation == "modbus_write" && request.Function is 5 or 6 && request.LocalEcho is null)
                throw Invalid("FC5/6 acknowledgements equal the request. Specify localEcho true or false for the adapter before TX.");
            return request;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
        {
            throw Invalid(ex.Message);
        }
    }

    private static AutomationModbusRequest FromFields(string operation, JsonElement args)
    {
        var function = (byte)Number(args, "function", 1, 16);
        var payload = function switch
        {
            <= 4 when operation != "modbus_write" => "quantity",
            5 or 6 when operation != "modbus_read" => "value",
            15 or 16 when operation != "modbus_read" => "values",
            _ => throw Invalid("Use FC1..4 for reads and FC5, 6, 15 or 16 for writes.")
        };
        var fields = "unitId function address " + payload;
        if (operation != "modbus_build") fields += " port instanceId requestId sessionGeneration durationMs localEcho reservationId";
        if (operation == "modbus_write") fields += " confirm";
        AutomationJsonValidation.CheckProperties(args, fields.Split(' '));
        if (operation == "modbus_write" &&
            (!args.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True))
            throw Invalid("Review the device, address and values with modbus_build. modbus_write requires confirm=true.");
        if (operation != "modbus_build")
        {
            _ = Text(args, "port", 128);
            if (args.TryGetProperty("instanceId", out _)) _ = Text(args, "instanceId", 128);
            if (args.TryGetProperty("requestId", out _)) _ = Text(args, "requestId", 128);
            if (args.TryGetProperty("durationMs", out _)) _ = Number(args, "durationMs", 1, 60000);
            if (args.TryGetProperty("sessionGeneration", out var generation) &&
                (generation.ValueKind != JsonValueKind.Number || !generation.TryGetInt64(out var number) || number < 1))
                throw Invalid("sessionGeneration must be a positive integer from status.");
        }

        var unit = Number(args, "unitId", 1, 247);
        var address = Number(args, "address", 0, 65535);
        if (function <= 4)
            return BuildRead(unit, function, address, Number(args, "quantity", 1, function <= 2 ? 2000 : 125));
        var maximum = function is 5 or 15 ? 1 : 65535;
        if (function is 5 or 6)
            return BuildWrite(unit, function, address, [(ushort)Number(args, "value", 0, maximum)]);
        var limit = function == 15 ? 1968 : 123;
        if (!args.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array ||
            values.GetArrayLength() < 1 || values.GetArrayLength() > limit)
            throw Invalid($"values must be an array of 1..{limit} integers.");
        var words = new ushort[values.GetArrayLength()];
        var index = 0;
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt16(out var word) || word > maximum)
                throw Invalid($"values[{index}] must be an integer from 0 to {maximum}.");
            words[index++] = word;
        }
        return BuildWrite(unit, function, address, words);
    }

    private static AutomationModbusRequest FromFrames(JsonElement args)
    {
        AutomationJsonValidation.CheckProperties(args, "requestHex", "responseHex", "localEcho");
        var packet = Frame(args, "requestHex", ModbusRtuFrame.MaximumBytes);
        if (packet.Length < 8 || packet[0] is < 1 or > 247 || ModbusRtuCrc.Compute(packet) != 0)
            throw Invalid("requestHex must be a complete unicast RTU request with valid CRC.");
        var unit = packet[0];
        var function = packet[1];
        var address = Word(packet, 2);
        var field = Word(packet, 4);
        var request = function switch
        {
            >= 1 and <= 4 => BuildRead(unit, function, address, field),
            5 or 6 => BuildWrite(unit, function, address, [function == 5 && field == 0xFF00 ? (ushort)1 : field]),
            15 or 16 => BuildWrite(unit, function, address, Unpack(packet, field)),
            _ => throw Invalid("Unsupported request function. Use FC1..4, 5, 6, 15 or 16.")
        };
        // Rebuilding also checks byte count, unused coil bits, single-coil
        // encoding and any extra bytes before the CRC.
        if (!packet.AsSpan().SequenceEqual(request.Packet))
            throw Invalid("Malformed requestHex for this Modbus function.");
        return request with { Response = Frame(args, "responseHex", MaxRxBytes) };
    }

    private static ushort[] Unpack(byte[] packet, int quantity)
    {
        var coils = packet[1] == 15;
        var byteCount = coils ? (quantity + 7) / 8 : quantity * 2;
        if (packet.Length != 9 + byteCount) throw Invalid("Invalid multiple-write request length.");
        var values = new ushort[quantity];
        for (var i = 0; i < quantity; i++)
            values[i] = coils ? (ushort)((packet[7 + i / 8] >> (i % 8)) & 1) : Word(packet, 7 + 2 * i);
        return values;
    }

    private static AutomationModbusRequest BuildRead(int unit, byte function, int address, int quantity)
    {
        var read = new ModbusReadRequest(unit, function, address, quantity);
        return new(read.BuildPacket(), read, null);
    }

    private static AutomationModbusRequest BuildWrite(int unit, byte function, int address, ushort[] values) =>
        new(function is 5 or 6
            ? ModbusRtuRequestBuilder.WriteSingle(unit, function, address, values[0])
            : ModbusRtuRequestBuilder.WriteMultiple(unit, function, address, values), null, values);

    private static ushort Word(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));

    private static int Number(JsonElement args, string name, int min, int max) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number) && number >= min && number <= max
            ? number : throw Invalid($"{name} must be an integer from {min} to {max}.");

    private static string Text(JsonElement args, string name, int max) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && text.Length <= max
            ? text : throw Invalid($"{name} must contain 1..{max} characters.");

    private static byte[] Frame(JsonElement args, string name, int maxBytes)
    {
        var text = Text(args, name, maxBytes * 4);
        var hex = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (hex.Length > maxBytes * 2 || hex.Length % 2 != 0 || hex.Any(c => !Uri.IsHexDigit(c)))
            throw Invalid($"{name} requires complete hex bytes including CRC, up to {maxBytes} bytes.");
        return Convert.FromHexString(hex);
    }

    private static AutomationException Invalid(string message) => new("invalid_argument", message);
}

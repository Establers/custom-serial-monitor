using System.Buffers.Binary;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Automation;

/// <summary>One unicast RTU transaction. The caller owns the connection, TX and RX capture.</summary>
public static class AutomationModbus
{
    public static void Validate(string operation, JsonElement args) => _ = AutomationModbusRequest.Parse(operation, args);

    public static AutomationResponse Offline(string operation, JsonElement args)
    {
        if (operation is not ("modbus_build" or "modbus_decode"))
            throw new AutomationException("unknown_operation", "Expected modbus_build or modbus_decode.");
        var request = AutomationModbusRequest.Parse(operation, args);
        var data = Evidence(request);
        return request.Response is { } rx ? Decode(request, rx, data) : AutomationResponse.Ok(data);
    }

    public static JsonElement CreateCapture(string operation, JsonElement args)
    {
        var request = LiveRequest(operation, args);
        return JsonSerializer.SerializeToElement(new
        {
            reservationId = args.String("reservationId"),
            port = args.String("port"), instanceId = args.String("instanceId"), requestId = args.String("requestId"),
            sessionGeneration = args.TryGetProperty("sessionGeneration", out var generation) ? generation.GetInt64() : (long?)null,
            durationMs = args.Integer("durationMs", 2000), previewBytes = AutomationModbusRequest.MaxRxBytes,
            command = request.Hex, txMode = "hex", lineEnding = "none", format = "hex"
        }, AutomationJson.Options);
    }

    public static AutomationResponse Complete(string operation, JsonElement args, AutomationResponse capture)
    {
        var request = LiveRequest(operation, args);
        var data = Evidence(request, capture.Data);
        if (!capture.Success)
            return capture with { Data = JsonSerializer.SerializeToElement(data, AutomationJson.Options) };
        if (!TryReadCapture(capture.Data, args, request, out var rx))
            return AutomationResponse.Fail("modbus_incomplete_capture",
                "A complete, matching, gap-free HEX capture is required. Inspect capture and page before any further TX.", data);
        return Decode(request, rx, data);
    }

    private static AutomationModbusRequest LiveRequest(string operation, JsonElement args) =>
        operation is "modbus_read" or "modbus_write" ? AutomationModbusRequest.Parse(operation, args)
            : throw new AutomationException("unknown_operation", "Expected modbus_read or modbus_write.");

    private static Dictionary<string, object> Evidence(AutomationModbusRequest request, JsonElement result = default)
    {
        var data = new Dictionary<string, object> { ["request"] = request.Describe() };
        if (result.ValueKind == JsonValueKind.Object)
            foreach (var field in result.EnumerateObject())
                if (field.Name is not ("request" or "response")) data[field.Name] = field.Value;
        return data;
    }

    // A valid prefix can hide a second response. Verify that the entire raw
    // capture belongs to this TX and fits in one page before decoding any part.
    private static bool TryReadCapture(JsonElement data, JsonElement args, AutomationModbusRequest request, out byte[] rx)
    {
        rx = [];
        try
        {
            var capture = data.GetProperty("capture");
            var page = data.GetProperty("page");
            var stored = capture.GetProperty("storedBytes").GetInt64();
            var generation = capture.GetProperty("sessionGeneration").GetInt64();
            if (capture.String("captureStatus") != "completed" || capture.String("sendStatus") != "sent" ||
                capture.String("txMode") != "hex" || capture.String("command") != request.Hex ||
                !string.Equals(capture.String("port"), args.String("port"), StringComparison.OrdinalIgnoreCase) ||
                capture.String("requestId") != args.String("requestId") ||
                (args.TryGetProperty("sessionGeneration", out var expected) && generation != expected.GetInt64()) ||
                capture.GetProperty("rxGapDetected").GetBoolean() || capture.GetProperty("droppedBytes").GetInt64() != 0 ||
                capture.GetProperty("serialErrors").GetInt64() != 0 || stored != capture.GetProperty("receivedBytes").GetInt64() ||
                stored is < 0 or > AutomationModbusRequest.MaxRxBytes ||
                string.IsNullOrWhiteSpace(capture.String("captureId")) || capture.String("captureId") != page.String("captureId") ||
                page.String("format") != "hex" || page.GetProperty("hasMore").GetBoolean() ||
                page.GetProperty("offset").GetInt64() != 0 || page.GetProperty("nextOffset").GetInt64() != stored ||
                page.GetProperty("totalBytes").GetInt64() != stored || page.String("text") is not { } hex || hex.Length != stored * 2)
                return false;
            rx = Convert.FromHexString(hex);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static AutomationResponse Decode(AutomationModbusRequest request, ReadOnlySpan<byte> rx, Dictionary<string, object> data)
    {
        // Do not search arbitrary RX for a matching subsequence. Only a known
        // adapter echo may precede the single complete expected response.
        var echoRemoved = request.LocalEcho == true && rx.StartsWith(request.Packet);
        if (echoRemoved) rx = rx[request.Packet.Length..];
        var decoded = request.Read is { } read
            ? ModbusResponseDecoder.DecodeRead(read, rx)
            : ModbusResponseDecoder.DecodeWrite(request.Packet, rx);
        var exactCopy = rx.SequenceEqual(request.Packet);
        // Even a valid acknowledgement can coincide with the first eight
        // bytes of an echoed multiple-write request when the CRC lines up.
        var possibleEcho = request.LocalEcho is null && decoded.Status == ModbusResponseStatus.Success &&
            request.Packet.AsSpan().StartsWith(rx);
        var hasCrc = exactCopy || HasResponseBoundary(rx);
        var (status, error) = rx.Length switch
        {
            0 => ("no_response", "No Modbus response was received."),
            _ when request.LocalEcho == true && !echoRemoved =>
                ("invalid_response", "The expected local echo is missing or different."),
            _ when possibleEcho || (exactCopy && request.Function is not (5 or 6)) =>
                ("ambiguous_response", "These bytes may be a local request echo. Check the adapter's echo mode."),
            _ when decoded.Status == ModbusResponseStatus.Success => ("ok", null),
            _ when decoded.Status == ModbusResponseStatus.Exception =>
                ("exception", $"Modbus exception {decoded.ExceptionCode}: {ModbusRtuFrame.ExceptionName(decoded.ExceptionCode!.Value)}."),
            _ when hasCrc && decoded.Status == ModbusResponseStatus.CrcError => ("crc_error", "Modbus response CRC mismatch."),
            _ => ("invalid_response", "Expected one complete response matching the requested unit, function and data layout.")
        };
        Span<byte> calculated = stackalloc byte[2];
        if (hasCrc) BinaryPrimitives.WriteUInt16LittleEndian(calculated, ModbusRtuCrc.Compute(rx[..^2]));
        data["response"] = new
        {
            status, hex = Convert.ToHexString(rx), echoRemoved,
            crcHex = hasCrc ? Convert.ToHexString(rx[^2..]) : null,
            expectedCrcHex = hasCrc ? Convert.ToHexString(calculated) : null,
            crcValid = hasCrc ? calculated.SequenceEqual(rx[^2..]) : (bool?)null,
            values = error is null && request.Read is not null ? decoded.Values : null,
            exceptionCode = status == "exception" ? decoded.ExceptionCode : null,
            exceptionName = status == "exception" ? ModbusRtuFrame.ExceptionName(decoded.ExceptionCode!.Value) : null
        };
        if (error is null) return AutomationResponse.Ok(data);
        if (request.Read is null) error += " Do not retry a write automatically.";
        return AutomationResponse.Fail("modbus_" + status, error, data);
    }

    // Do not report the tail of truncated or concatenated RX as a frame CRC.
    private static bool HasResponseBoundary(ReadOnlySpan<byte> rx) =>
        rx.Length is >= 5 and <= ModbusRtuFrame.MaximumBytes && rx[1] switch
        {
            >= 1 and <= 4 => rx.Length == rx[2] + 5,
            5 or 6 or 15 or 16 => rx.Length == 8,
            >= 0x80 => rx.Length == 5,
            _ => false
        };
}

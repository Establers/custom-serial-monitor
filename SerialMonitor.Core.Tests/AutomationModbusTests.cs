using System.Buffers.Binary;
using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Tests;

public sealed class AutomationModbusTests
{
    private const string Query = "010300000002C40B";
    private const string Reply = "01030400FA00311BD6";

    [Fact]
    public void OfflineCommandsBuildAndVerifyKnownWireExample()
    {
        var build = CliModbusInput.Parse(["build", "--unit", "1", "--function", "3", "--address=0", "--quantity", "2", "--json"]);
        Assert.Equal("modbus_build", build.Operation);
        var preview = AutomationModbus.Offline(build.Operation, build.Arguments);
        Assert.True(preview.Success);
        var request = preview.Data.GetProperty("request");
        Assert.Equal(Query, request.String("hex"));
        Assert.Equal("C40B", request.String("crcHex"));
        Assert.Equal(1, request.GetProperty("endAddress").GetInt32());
        Assert.False(preview.Data.TryGetProperty("capture", out _));
        Assert.Throws<AutomationException>(() => AutomationModbus.CreateCapture(build.Operation, build.Arguments));

        var decode = CliModbusInput.Parse(["decode", "--request-hex", Query, "--response-hex", "01 03 04 00 fa 00 31 1b d6"]);
        var decoded = AutomationModbus.Offline(decode.Operation, decode.Arguments);
        Assert.True(decoded.Success);
        var response = decoded.Data.GetProperty("response");
        Assert.Equal(Reply, response.String("hex"));
        Assert.Equal("ok", response.String("status"));
        Assert.True(response.GetProperty("crcValid").GetBoolean());
        Assert.Equal(new[] { 250, 49 }, response.GetProperty("values").Deserialize<int[]>());
    }

    [Theory]
    [InlineData(1, 2000)]
    [InlineData(2, 2000)]
    [InlineData(3, 125)]
    [InlineData(4, 125)]
    public void MaximumReadAndMatchingEchoAreHandledInOneBoundedPage(byte function, int quantity)
    {
        var args = Json(new { unitId = 247, function, address = 65536 - quantity, quantity, port = "COM7", localEcho = true });
        var command = AutomationModbus.CreateCapture("modbus_read", args);
        var request = command.String("command")!;
        var frame = WithCrc([247, function, 250, .. Enumerable.Repeat((byte)255, 250)]);
        Assert.True((frame.Length + request.Length) / 2 <= command.GetProperty("previewBytes").GetInt32());
        var result = Decode(request, request + frame, true);
        Assert.True(result.Success);
        var response = result.Data.GetProperty("response");
        Assert.True(response.GetProperty("echoRemoved").GetBoolean());
        Assert.Equal(quantity, response.GetProperty("values").GetArrayLength());
        Assert.Equal(function <= 2 ? 1 : 65535, response.GetProperty("values")[0].GetInt32());
        Assert.False(Decode(request, frame, true).Success);
        Assert.False(Decode(request, request + frame).Success);
        Assert.Equal("modbus_no_response", Decode(request, request, true).Error?.Code);
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 65535)]
    public void SingleWritesRequireExplicitAdapterEchoPolicyBeforeTransmission(byte function, ushort value)
    {
        string[] write = ["write", "--unit", "1", "--function", function.ToString(), "--address", "0", "--value", value.ToString(),
            "--port", "COM7", "--confirm", "true"];
        Assert.Throws<ArgumentException>(() => CliModbusInput.Parse(write));
        var args = CliModbusInput.Parse([.. write, "--local-echo", "false"]);
        var packet = AutomationModbus.CreateCapture(args.Operation, args.Arguments).String("command")!;
        Assert.Equal(Convert.ToHexString(ModbusRtuRequestBuilder.WriteSingle(1, function, 0, value)), packet);
        Assert.Equal("modbus_ambiguous_response", Decode(packet, packet).Error?.Code);
        Assert.Equal("modbus_no_response", Decode(packet, packet, true).Error?.Code);
        Assert.True(Decode(packet, packet, false).Success);
        Assert.True(Decode(packet, packet + packet, true).Success);
        Assert.False(Decode(packet, packet + packet, false).Success);
        Assert.False(Decode(packet, WithCrc([1, function, 0, 1, 0, 0]), false).Success);
    }

    [Theory]
    [InlineData(15, 1968)]
    [InlineData(16, 123)]
    public void MultipleWritesRequireTheMatchingAddressAndCount(byte function, int quantity)
    {
        var values = Enumerable.Range(0, quantity).Select(i => i % 2).ToArray();
        var write = CliModbusInput.Parse(["write", "--port", "COM8", "--unit", "17", "--function", function.ToString(),
            "--address", "1", "--values", string.Join(',', values), "--confirm", "true"]);
        var request = AutomationModbus.CreateCapture(write.Operation, write.Arguments).String("command")!;
        var ack = Convert.FromHexString(request[..12]);
        var result = Decode(request, WithCrc(ack));
        Assert.True(result.Success);
        Assert.Equal(values, result.Data.GetProperty("request").GetProperty("values").Deserialize<int[]>());
        Assert.False(result.Data.GetProperty("response").TryGetProperty("values", out _));
        ack[5] ^= 1;
        Assert.False(Decode(request, WithCrc(ack)).Success);
        Assert.False(Decode(request, request).Success);
    }

    [Fact]
    public void AValidCrcCanAlsoBeTheBeginningOfAnAdapterEcho()
    {
        // CRC = 02 6C, which is also the byte count and first data byte.
        var request = WithCrc([1, 16, 8, 16, 0, 1, 2, 0x6C, 0]);
        var prefix = request[..16];
        Assert.Equal("modbus_ambiguous_response", Decode(request, prefix).Error?.Code);
        Assert.True(Decode(request, prefix, false).Success);
        Assert.True(Decode(request, request + prefix, true).Success);
        var coilEcho = Convert.ToHexString(ModbusRtuRequestBuilder.Read(1, 1, 0x0300, 21));
        Assert.False(Decode(coilEcho, coilEcho).Success);
    }

    [Fact]
    public void NonmatchingCorruptOrInterleavedRxNeverYieldsValues()
    {
        var badCrc = Decode(Query, Reply[..^2] + "00");
        Assert.Equal("modbus_crc_error", badCrc.Error?.Code);
        Assert.Equal("1BD6", badCrc.Data.GetProperty("response").String("expectedCrcHex"));
        foreach (var rx in new[] { WithCrc([1, 4, 4, 0, 250, 0, 49]), WithCrc([2, 3, 4, 0, 250, 0, 49]),
                     WithCrc([1, 3, 2, 0, 1]), Reply[..^2], Reply + "00", "FF" + Reply, Reply + Reply, Query + Reply })
        {
            var result = Decode(Query, rx);
            Assert.Equal("modbus_invalid_response", result.Error?.Code);
            Assert.False(result.Data.GetProperty("response").TryGetProperty("values", out _));
        }
        Assert.Equal("modbus_ambiguous_response", Decode(Query, Query).Error?.Code);
        Assert.False(Decode(Query, Reply + Reply).Data.GetProperty("response").TryGetProperty("crcHex", out _));
        var exception = Decode(Query, WithCrc([1, 0x83, 2]));
        Assert.Equal("modbus_exception", exception.Error?.Code);
        var response = exception.Data.GetProperty("response");
        Assert.Equal(2, response.GetProperty("exceptionCode").GetInt32());
        Assert.Equal("Illegal data address", response.String("exceptionName"));
        Assert.True(response.GetProperty("crcValid").GetBoolean());
        Assert.False(Decode(WithCrc([1, 2, 0, 1, 0, 1]), WithCrc([1, 2, 1, 2])).Success);
    }

    [Fact]
    public void RawRequestsMustBeCanonicalAndBounded()
    {
        foreach (var invalid in new[] { "00", "0G", Query[..^1], Query[..^2] + "FF", new string('0', 1026),
            WithCrc([0, 6, 0, 0, 0, 2]), WithCrc([1, 5, 0, 0, 0, 1]), WithCrc([1, 3, 255, 255, 0, 2]),
            WithCrc([1, 15, 0, 0, 0, 1, 1, 3]), WithCrc([1, 16, 0, 0, 0, 1, 3, 0, 1]), WithCrc([1, 16, 0, 0, 255, 255, 2, 1, 2]) })
            Assert.Equal("invalid_argument", Assert.Throws<AutomationException>(() => Decode(invalid, Reply)).Code);
        Assert.Throws<AutomationException>(() => Decode(Query, new string('0', 1026)));
    }

    [Theory]
    [InlineData("""{"unitId":1,"function":3,"address":0,"quantity":2}""")]
    [InlineData("""{"unitId":0,"function":6,"address":0,"value":1,"localEcho":false,"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":6,"address":0,"value":1,"localEcho":false,"confirm":"true"}""")]
    [InlineData("""{"unitId":1,"function":6,"address":0,"value":1,"localEcho":"false","confirm":true}""")]
    [InlineData("""{"unitId":1,"function":5,"address":0,"value":2,"localEcho":false,"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":[1],"confirm":false}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":[1],"confirm":false,"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":15,"address":0,"values":[1,2],"confirm":true}""")]
    [InlineData("""{"unitId":"1","function":16,"address":0,"values":[1],"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":[65536],"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":["1"],"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":[1],"value":1,"confirm":true}""")]
    [InlineData("""{"unitId":1,"function":16,"address":0,"values":[1],"confirm":true,"txMode":"text"}""")]
    [InlineData("""{"unitId":1,"function":16,"address":65535,"values":[1,2],"confirm":true}""")]
    public void InvalidWritesCannotCreateCapture(string json)
    {
        var args = JsonSerializer.Deserialize<JsonElement>(json[..^1] + ",\"port\":\"COM7\"}");
        Assert.Equal("invalid_argument", Assert.Throws<AutomationException>(() => AutomationModbus.CreateCapture("modbus_write", args)).Code);
    }

    [Fact]
    public void ReadFlagsRequireExactTargetAndRejectWrongParameters()
    {
        string[] read = ["read", "--unit", "1", "--function", "3", "--address", "0", "--quantity", "2"];
        Assert.Throws<ArgumentException>(() => CliModbusInput.Parse(read));
        foreach (var extra in new[] { "--unit 1", "--generation 0", "--duration-ms 0", "--duration-ms 60001",
                     "--address 1", "--quantity 2", "--confirm true", "--value 1", "--local-echo 1", "--format text" })
            Assert.Throws<ArgumentException>(() => CliModbusInput.Parse([.. read, "--port", "COM7", .. extra.Split(' ')]));
        Assert.Throws<ArgumentException>(() => CliModbusInput.Parse(["read", "--unit", "1", "--function", "6",
            "--address", "0", "--value", "1", "--port", "COM7"]));
        var call = CliModbusInput.Parse([.. read, "--port", "COM7", "--generation", "3000000000", "--request-id", "r",
            "--instance", "gui", "--duration-ms", "150"]);
        var capture = AutomationModbus.CreateCapture(call.Operation, call.Arguments);
        Assert.Equal("hex", capture.String("txMode"));
        Assert.Equal("hex", capture.String("format"));
        Assert.Equal("none", capture.String("lineEnding"));
        Assert.Equal(Query, capture.String("command"));
        Assert.Equal("gui", capture.String("instanceId"));
        Assert.Equal("r", capture.String("requestId"));
        Assert.Equal(3000000000L, capture.GetProperty("sessionGeneration").GetInt64());
        Assert.Equal(150, capture.GetProperty("durationMs").GetInt32());
    }

    [Fact]
    public void CaptureFailureOrMissingEvidenceCannotBecomeSuccess()
    {
        var args = Json(new { port = "COM7", sessionGeneration = 8, unitId = 1, function = 3, address = 0, quantity = 2 });
        var capture = new CaptureResult("id", "completed", "sent", Query, "COM7", 8, default, default, 2000,
            9, 9, 0, 0, false, null, "raw", "text", "hex", "none", "hex");
        var page = new CapturePage("id", "hex", 0, 9, 9, false, Reply);
        AutomationResponse Complete(CaptureResult result, CapturePage? part) =>
            AutomationModbus.Complete("modbus_read", args, AutomationResponse.Ok(new { capture = result, page = part }));
        Assert.True(Complete(capture, page).Success);
        foreach (var invalid in new[] { capture with { RxGapDetected = true }, capture with { Port = "COM8" },
                     capture with { SendStatus = "unknown" }, capture with { SessionGeneration = 9 }, capture with { StoredBytes = 8 },
                     capture with { Command = "00" }, capture with { SerialErrors = 1 }, capture with { DroppedBytes = 1 } })
            Assert.Equal("modbus_incomplete_capture", Complete(invalid, page).Error?.Code);
        foreach (var invalid in new[] { page with { Offset = 1 }, page with { HasMore = true }, page with { TotalBytes = 10 },
                     page with { Format = "text" }, page with { CaptureId = "other" }, page with { Text = new string('z', 18) }, null })
            Assert.Equal("modbus_incomplete_capture", Complete(capture, invalid).Error?.Code);
        var interrupted = AutomationResponse.Fail("canceled", "Stopped", new { capture, page });
        var failure = AutomationModbus.Complete("modbus_read", args, interrupted);
        Assert.Equal(interrupted.Error, failure.Error);
        Assert.Equal("sent", failure.Data.GetProperty("capture").String("sendStatus"));
        Assert.Equal(Reply, failure.Data.GetProperty("page").String("text"));
        Assert.False(failure.Data.TryGetProperty("response", out _));
        Assert.Equal("modbus_no_response", Complete(capture with { ReceivedBytes = 0, StoredBytes = 0 },
            page with { TotalBytes = 0, NextOffset = 0, Text = "" }).Error?.Code);
    }

    private static JsonElement Json(object fields) => JsonSerializer.SerializeToElement(fields, AutomationJson.Options);
    private static AutomationResponse Decode(string requestHex, string responseHex, bool? localEcho = null) =>
        AutomationModbus.Offline("modbus_decode", Json(new { requestHex, responseHex, localEcho }));

    private static string WithCrc(byte[] body)
    {
        var packet = new byte[body.Length + 2];
        body.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(^2), ModbusRtuCrc.Compute(body));
        return Convert.ToHexString(packet);
    }
}

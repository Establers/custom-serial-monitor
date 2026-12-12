using System.Buffers.Binary;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Tests;

public sealed class ModbusReadExampleTests
{
    [Fact]
    public void ExampleMustBeAnIntactMatchingReadWithCorrectByteCountAndPadding()
    {
        var pair = new ModbusReadExample { RequestHex = "01 03 00 00 00 02 C4 0B", ResponseHex = "01 03 04 00 FA 00 31 1B D6" };
        Assert.Equal(new ModbusReadRequest(1, 3, 0, 2), pair.Decode().Request);
        foreach (var invalid in new[] { "00xx", "010300000002C40C", Hex([1, 6, 0, 0, 0, 2]), Hex([0, 3, 0, 0, 0, 2]),
                     Hex([1, 3, 255, 255, 0, 2]), Hex([1, 3, 0, 0, 0, 0]) })
        {
            pair.RequestHex = invalid;
            Assert.Throws<ArgumentException>(() => pair.Decode());
        }
        pair.RequestHex = Hex([1, 1, 0, 9, 0, 1]);
        foreach (var invalid in new[] { Hex([1, 1, 1, 2]), Hex([2, 1, 1, 1]), Hex([1, 2, 1, 1]), Hex([1, 1, 2, 0, 0]),
                     Hex([1, 0x81, 2]), "010101010000", new string('0', 1025) })
        {
            pair.ResponseHex = invalid;
            Assert.Throws<ArgumentException>(() => pair.Decode());
        }
        pair.ResponseHex = Hex([1, 1, 1, 1]);
        Assert.Equal(9, pair.Decode().Request.Address);
    }

    [Fact]
    public void ExamplesCanBeOmittedButCannotBeEmptyNullOrUnbounded()
    {
        const string product = """
            {"schemaVersion":1,"name":"meter","unitId":1,"points":[{"area":1,"address":0,"name":"on","initialValue":"0"}]}
            """;
        var legacy = ModbusSensorDefinition.Parse(product);
        Assert.Null(legacy.ReadExamples);
        foreach (var invalid in new[] { "null", "[]", "[null]" })
            Assert.Throws<ArgumentException>(() => ModbusSensorDefinition.Parse(product[..^1] + ",\"readExamples\":" + invalid + "}"));
        legacy.ReadExamples = new ModbusReadExample[33];
        Assert.Contains("32", Assert.Throws<ArgumentException>(legacy.Validate).Message);
    }

    private static string Hex(byte[] body)
    {
        var packet = new byte[body.Length + 2];
        body.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(^2), ModbusRtuCrc.Compute(body));
        return Convert.ToHexString(packet);
    }
}

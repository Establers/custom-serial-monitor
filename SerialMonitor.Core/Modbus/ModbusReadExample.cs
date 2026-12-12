using System.Buffers.Binary;
using System.Text.Json.Serialization;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Modbus;

// The request supplies the wire address, which a read response does not contain.
public sealed class ModbusReadExample
{
    [JsonRequired] public string RequestHex { get; set; } = "";
    [JsonRequired] public string ResponseHex { get; set; } = "";

    public (ModbusReadRequest Request, byte[] Response) Decode()
    {
        var request = Parse(RequestHex, 32);
        if (request.Length != 8 || ModbusRtuCrc.Compute(request) != 0 || request[1] is < 1 or > 4)
            throw new ArgumentException("예시 요청은 CRC를 포함한 FC01–04 읽기 패킷 8바이트를 입력하세요.");
        var read = new ModbusReadRequest(request[0], request[1], BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(2)),
            BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(4)));
        try { read.Validate(); }
        catch (ArgumentException ex) { throw new ArgumentException("예시 요청의 장치 ID와 주소 범위를 확인하세요.", ex); }
        var response = Parse(ResponseHex, 1024);
        if (ModbusResponseDecoder.DecodeRead(read, response).Status != ModbusResponseStatus.Success)
            throw new ArgumentException("예시 응답의 장치 ID·기능 코드·길이·CRC가 요청과 맞는지 확인하세요.");
        return (read, response);
    }

    private static byte[] Parse(string hex, int maximum)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length > maximum)
            throw new ArgumentException("예시 요청과 응답의 전체 HEX를 입력하세요.");
        try { return Convert.FromHexString(string.Concat(hex.Where(c => !char.IsWhiteSpace(c)))); }
        catch (FormatException ex) { throw new ArgumentException("HEX는 00–FF 두 자리씩 입력하세요.", ex); }
    }
}

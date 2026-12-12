using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;

namespace SerialMonitor.Core.Tests;

public sealed class ModbusRegisterTableTests
{
    private static ModbusSensorDefinition Csv(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return ModbusRegisterTable.Read(stream, "제품.CSV", default);
    }

    [Fact]
    public void CsvPreservesQuotedNamesAddressesAndEngineeringValuesThroughJsonAndSimulator()
    {
        var definition = Csv("\uFEFF" + """"
            unitId,productName,FC,address,name,type,scale,unit,initialValue,swapBytes,swapWords,writable,bitFields
            7,장치,FC03,0x10,"온도, ""외부""",Int16,0.1,°C,-2.5,0,0,TRUE,
            ,,03,40001,경보,UInt32,1,,2147483697,true,true,,0=운전;4-6=모드;31=경보
            ,,4,16,전력,Float32,0.01,kW,1.25,,,,
            ,,1,65535,출력,,,,1,,,1,
            ,,2,65535,입력,,,,,,,,
            """");
        var json = JsonSerializer.Serialize(definition, ModbusSensorDefinition.JsonOptions);
        var product = ModbusSensorDefinition.Parse(json);
        Assert.Equal((1, "장치", 7, "제품.CSV"), (product.SchemaVersion, product.Name, product.UnitId, product.Source));
        var temperature = product.Points[0];
        Assert.Equal((16, "온도, \"외부\"", ModbusValueType.Int16, .1, "°C", "-2.5", true),
            (temperature.Address, temperature.Name, temperature.ValueType, temperature.Scale, temperature.Unit, temperature.InitialValue, temperature.Writable));
        var status = product.Points[1];
        Assert.Equal(40001, status.Address);
        Assert.True(status.SwapBytes && status.SwapWords);
        Assert.Equal(new[] { ("운전", 0, 1), ("모드", 4, 3), ("경보", 31, 1) },
            status.BitFields!.Select(field => (field.Name, field.Offset, field.Width)));
        Assert.Equal(ModbusValueType.Float32, product.Points[2].ValueType);
        Assert.Equal("0", product.Points[4].InitialValue);
        var engine = new ModbusSensorEngine(product);
        Assert.Equal("070302FFE7", Convert.ToHexString(engine.Respond(ModbusRtuRequestBuilder.Read(7, 3, 16, 1))![..^2]));
        Assert.Equal("07030431000080", Convert.ToHexString(engine.Respond(ModbusRtuRequestBuilder.Read(7, 3, 40001, 2))![..^2]));
        Assert.Equal("07010101", Convert.ToHexString(engine.Respond(ModbusRtuRequestBuilder.Read(7, 1, 65535, 1))![..^2]));
    }

    [Fact]
    public void LegacyPointStaysUnchangedAndFullWidthFieldUsesAll32Bits()
    {
        var product = Csv("area,address,name\n3,0,기본");
        Assert.Equal(("제품", 1), (product.Name, product.UnitId));
        var json = JsonSerializer.Serialize(product, ModbusSensorDefinition.JsonOptions);
        Assert.DoesNotContain("bitFields", json);
        Assert.Null(ModbusSensorDefinition.Parse(json).Points[0].BitFields);
        var point = Csv("area,address,name,type,bits\n4,0,상태,Int32,0-31=전체").Points[0];
        Assert.Equal(uint.MaxValue, Assert.Single(point.BitFields!).Extract(uint.MaxValue));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""[{"name":"missing offset"}]""")]
    [InlineData("""[{"name":"a","offset":1,"width":0}]""")]
    [InlineData("""[{"name":"a","offset":1,"width":2147483647}]""")]
    [InlineData("""[{"name":"a","offset":15,"width":2}]""")]
    [InlineData("""[{"name":"a","offset":1,"width":2},{"name":"b","offset":2}]""")]
    [InlineData("""[{"name":"a","offset":0,"script":"run"}]""")]
    public void JsonAlsoValidatesBitFields(string fields)
    {
        var json = $$"""
            {"schemaVersion":1,"unitId":1,"name":"Sensor","points":[
              {"area":3,"address":0,"name":"Status","initialValue":"0","bitFields":{{fields}}}
            ]}
            """;
        Assert.ThrowsAny<Exception>(() => ModbusSensorDefinition.Parse(json));
    }

    [Theory]
    [InlineData("area,address,name,address\n3,1,a,2", 1)]
    [InlineData("area,name\n3,온도", 1)]
    [InlineData("area,address,name,scle\n3,1,a,1", 1)]
    [InlineData("area,address,name\n3,0,\"abc", 2)]
    [InlineData("area,address,name\n3,-1,a", 2)]
    [InlineData("area,address,name\n3,65536,a", 2)]
    [InlineData("area,address,name\n3,2,a,extra", 2)]
    [InlineData("area,address,name,type\n3,65535,a,Int32", 2)]
    [InlineData("area,address,name,type\n3,0,a,Float32\n\n3,1,b,UInt16", 4)]
    [InlineData("area,address,name,type\n3,0,a,2", 2)]
    [InlineData("area,address,name,scale\n3,0,a,0", 2)]
    [InlineData("area,address,name,scale\n3,0,a,NaN", 2)]
    [InlineData("area,address,name,scale,initialValue\n3,0,a,0.1,1.25", 2)]
    [InlineData("area,address,name,writable\n4,0,a,true", 2)]
    [InlineData("area,address,name,swapBytes\n3,0,a,on", 2)]
    [InlineData("area,address,name,bits\n1,0,a,0=알람", 2)]
    [InlineData("area,address,name,type,bits\n3,0,a,Float32,0=알람", 2)]
    [InlineData("area,address,name,bits\n3,0,a,2-4=운전;4=이상", 2)]
    [InlineData("area,address,name,bits\n3,0,a,16=이상", 2)]
    [InlineData("area,address,name,bits\n3,0,a,1-0=이상", 2)]
    [InlineData("area,address,name,bits\n3,0,a,1", 2)]
    [InlineData("area,address,name,unitId\n3,0,a,1\n3,1,b,2", 3)]
    public void RejectsInvalidRowsWithoutGuessing(string text, int number) =>
        Assert.StartsWith($"{number}행", Assert.Throws<InvalidDataException>(() => Csv(text)).Message);

    [Fact]
    public void LimitsAndCancellationAreEnforced()
    {
        Assert.Throws<InvalidDataException>(() => Csv("area,address,name"));
        Assert.Throws<InvalidDataException>(() => Csv("area,address,name\n" + string.Join('\n', Enumerable.Range(0, 1025).Select(i => $"3,{i},a"))));
        using var large = new MemoryStream(new byte[2 * 1024 * 1024 + 1]);
        Assert.Throws<InvalidDataException>(() => ModbusRegisterTable.Read(large, "a.xlsx", default));
        Assert.Throws<OperationCanceledException>(() => ModbusRegisterTable.Read(large, "a.xlsx", new(true)));
    }

    [Fact]
    public void XlsxResolvesWorkbookRelationshipRichStringsAndSparseCells()
    {
        using var file = Workbook("""<c r="E7"><v>0.25</v></c><c r="F7" t="b"><v>1</v></c>""");
        var product = ModbusRegisterTable.Read(file, "Status.xlsx", default);
        var point = Assert.Single(product.Points);
        Assert.Equal(("상태", 3, 17, "", .25, true), (point.Name, point.Area, point.Address, point.Unit, point.Scale, point.SwapBytes));
    }

    [Fact]
    public void XlsxRejectsEvenCachedFormulas()
    {
        using var file = Workbook("""<c r="E7"><f>1/2</f><v>0.5</v></c>""");
        Assert.Contains("E7", Assert.Throws<InvalidDataException>(() => ModbusRegisterTable.Read(file, "a.xlsx", default)).Message);
    }

    private static MemoryStream Workbook(string tail)
    {
        var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Part(string path, string xml)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(xml);
            }
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Part("xl/workbook.xml", $"""
                <workbook xmlns="{ns}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="map" sheetId="5" r:id="rId2"/></sheets>
                </workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", """<Relationships><Relationship Id="rId2" Target="worksheets/sheet5.xml"/></Relationships>""");
            Part("xl/sharedStrings.xml", $"""<sst xmlns="{ns}"><si><r><t>상</t></r><r><t>태</t></r></si></sst>""");
            Part("xl/worksheets/sheet5.xml", $"""
                <worksheet xmlns="{ns}"><sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>영역</t></is></c><c r="B1" t="inlineStr"><is><t>주소</t></is></c>
                <c r="C1" t="inlineStr"><is><t>이름</t></is></c><c r="D1" t="inlineStr"><is><t>단위</t></is></c>
                <c r="E1" t="inlineStr"><is><t>배율</t></is></c><c r="F1" t="inlineStr"><is><t>바이트 교환</t></is></c></row>
                <row r="7"><c r="A7"><v>3</v></c><c r="B7"><v>17</v></c><c r="C7" t="s"><v>0</v></c>{tail}</row>
                </sheetData></worksheet>
                """);
        }
        file.Position = 0;
        return file;
    }
}

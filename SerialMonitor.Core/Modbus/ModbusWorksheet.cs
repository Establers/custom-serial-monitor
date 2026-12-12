using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace SerialMonitor.Core.Modbus;

// Read only the single worksheet's stored values. Never extract files, follow external links or evaluate formulas.
internal static class ModbusWorksheet
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static IEnumerable<(int, string[])> Read(Stream input, CancellationToken token)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var sheets = Part(zip, "xl/workbook.xml").Element(Main + "sheets")?.Elements(Main + "sheet").ToArray();
        if (sheets is not [var sheet] || sheet.Attribute(Relationships + "id") is not { } id)
            throw new InvalidDataException("레지스터 표 한 시트만 새 XLSX 파일로 저장하세요.");
        var link = Part(zip, "xl/_rels/workbook.xml.rels").Elements()
            .SingleOrDefault(element => (string?)element.Attribute("Id") == id.Value);
        if (link?.Attribute("Target") is not { } target || (string?)link.Attribute("TargetMode") == "External")
            throw new InvalidDataException("XLSX 시트를 찾을 수 없어요.");
        var path = target.Value.StartsWith('/') ? target.Value[1..] : "xl/" + target.Value;
        var strings = zip.GetEntry("xl/sharedStrings.xml") is null ? [] :
            Part(zip, "xl/sharedStrings.xml").Elements(Main + "si").Select(Text).ToArray();
        token.ThrowIfCancellationRequested();
        var data = Part(zip, path).Element(Main + "sheetData") ?? throw new InvalidDataException("시트에 표가 없어요.");
        var number = 0;
        foreach (var row in data.Elements(Main + "row"))
        {
            token.ThrowIfCancellationRequested();
            var rowNumber = (int?)row.Attribute("r") ?? number + 1;
            if (rowNumber <= number || rowNumber > 1048576) throw new InvalidDataException("시트의 행 번호를 확인하세요.");
            number = rowNumber;
            var cells = new List<string>();
            foreach (var cell in row.Elements(Main + "c"))
            {
                var reference = (string?)cell.Attribute("r");
                if (cell.Element(Main + "f") is not null)
                    throw new InvalidDataException($"{number}행 {reference} · 수식 대신 계산된 값을 붙여 넣으세요.");
                var value = (string?)cell.Element(Main + "v") ?? "";
                var text = (string?)cell.Attribute("t") switch
                {
                    "inlineStr" => Text(cell.Element(Main + "is")),
                    "s" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < strings.Length => strings[index],
                    null or "n" or "b" or "str" => value,
                    _ => throw new InvalidDataException($"{number}행 {reference} · 셀을 숫자나 텍스트로 입력하세요.")
                };
                // Excel omits empty cells, so the cell reference, not its ordinal, determines the column.
                if (text.Length == 0 && reference is not null) continue;
                var column = cells.Count;
                if (reference is not null)
                {
                    if (reference.Length < 2 || reference[1..] != number.ToString(CultureInfo.InvariantCulture))
                        throw new InvalidDataException($"{number}행 · 셀 주소를 확인하세요.");
                    column = reference[0] - 'A';
                }
                if (column < cells.Count || column >= 26)
                    throw new InvalidDataException($"{number}행 · A–Z 열의 셀 주소를 확인하세요.");
                while (cells.Count < column) cells.Add("");
                cells.Add(text);
            }
            if (cells.Sum(cell => cell.Length) > 8192) throw new InvalidDataException($"{number}행 · 한 행은 8192자까지 읽을 수 있어요.");
            yield return (number, cells.ToArray());
        }
    }

    private static string Text(XElement? item) => item is null ? "" :
        XmlConvert.DecodeName(string.Concat(item.Elements().Select(element =>
            element.Name == Main + "t" ? element.Value : element.Name == Main + "r" ? element.Element(Main + "t")?.Value : "")));

    private static XElement Part(ZipArchive archive, string name)
    {
        const int maximum = 4 * 1024 * 1024;
        var part = archive.GetEntry(name) ?? throw new InvalidDataException("XLSX 파일의 일부가 없어요. 파일을 다시 저장하세요.");
        if (part.Length > maximum) throw new InvalidDataException("XLSX 내부 파일은 각각 4 MiB까지 읽을 수 있어요.");
        using var stream = part.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maximum
        });
        return XElement.Load(reader);
    }
}

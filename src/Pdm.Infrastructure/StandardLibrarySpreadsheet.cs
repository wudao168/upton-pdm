using System.IO.Compression;
using System.Xml.Linq;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public static class StandardLibrarySpreadsheet
{
    private const int MaxXmlBytes = 5 * 1024 * 1024;
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly string[][] Headers =
    [
        ["分类", "标准分类"], ["名称", "物料名称"], ["料号", "物料编码", "料品编码"],
        ["型号", "规格型号"], ["品牌"], ["备注说明", "备注"], ["选型建议"]
    ];

    public static IReadOnlyList<StandardLibrarySpreadsheetRow> Read(Stream input)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml") ?? throw new PdmRuleException("未找到Excel的第一张工作表。");
        if (sheet.Length > MaxXmlBytes || archive.GetEntry("xl/sharedStrings.xml")?.Length > MaxXmlBytes)
            throw new PdmRuleException("Excel工作表过大，请拆分后重试。");
        var strings = MaterialImportWorkbook.ReadSharedStrings(archive);
        using var stream = sheet.Open();
        var rows = XDocument.Load(stream).Descendants(Ns + "row").ToArray();
        if (rows.Length == 0) throw new PdmRuleException("Excel没有表头，请使用标准物料导入模板。");
        var headings = MaterialImportWorkbook.ReadCells(rows[0], Ns, strings);
        var columns = Headers.Select(names => headings.Where(cell => names.Contains(cell.Value)).Select(cell => cell.Key).ToArray()).ToArray();
        if (columns.Any(matches => matches.Length != 1))
            throw new PdmRuleException("Excel第一行须包含分类、名称、料号、型号、品牌、备注说明和选型建议，每列表头只出现一次。");
        var result = new List<StandardLibrarySpreadsheetRow>();
        foreach (var row in rows.Skip(1))
        {
            var cells = MaterialImportWorkbook.ReadCells(row, Ns, strings);
            string Value(int field) => cells.GetValueOrDefault(columns[field][0], "");
            var fileCells = row.Elements(Ns + "c").ToArray();
            var formula = fileCells.Any(cell => cell.Element(Ns + "f") is not null);
            if (!formula && Enumerable.Range(0, Headers.Length).All(field => Value(field).Length == 0)) continue;
            if (result.Count >= StandardLibrarySpreadsheetRules.MaxRows)
                throw new PdmRuleException($"单次最多导入{StandardLibrarySpreadsheetRules.MaxRows}行。");
            var line = (int?)row.Attribute("r") ?? result.Count + 2;
            var codeCell = fileCells.FirstOrDefault(cell => MaterialImportWorkbook.ColumnIndex((string?)cell.Attribute("r") ?? "") == columns[2][0]);
            var codeType = (string?)codeCell?.Attribute("t");
            var error = formula ? "请将公式转换为值后再导入。"
                : Value(2).Length > 0 && codeType is not ("s" or "inlineStr" or "str")
                    ? "料号须按文本保存，以保留前导零。" : null;
            result.Add(new(line, Value(0), Value(1), Value(2), Value(3), Value(4), Value(5), Value(6), error));
        }
        if (result.Count == 0) throw new PdmRuleException("Excel没有可导入的数据行。");
        return result;
    }

    public static byte[] Template()
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Write(string path, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
            Write("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Write("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Write("xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="标准物料导入" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Write("xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Write("xl/styles.xml", """
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <fonts count="1"><font><sz val="11"/><name val="Microsoft YaHei"/></font></fonts>
                  <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
                  <borders count="1"><border/></borders>
                  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                  <cellXfs count="2">
                    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                    <xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                  </cellXfs>
                  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
            Write("xl/worksheets/sheet1.xml", new XElement(Ns + "worksheet",
                new XElement(Ns + "cols", new XElement(Ns + "col", new XAttribute("min", 1), new XAttribute("max", 7),
                    new XAttribute("width", 25), new XAttribute("customWidth", 1), new XAttribute("style", 1))),
                new XElement(Ns + "sheetData",
                    new XElement(Ns + "row", new XAttribute("r", 1), Headers.Select((header, index) =>
                        new XElement(Ns + "c", new XAttribute("r", $"{(char)('A' + index)}1"),
                            new XAttribute("t", "inlineStr"), new XElement(Ns + "is", new XElement(Ns + "t", header[0]))))))).ToString());
        }
        return output.ToArray();
    }
}

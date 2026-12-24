using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public static class ProjectOplWorkbook
{
    private const int MaxXmlBytes = 16 * 1024 * 1024;
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly Dictionary<string, string> Headers = ReadHeaders();
    private static readonly string[] ImportFields = ["number", "project", "priority", "status", "description", "solution", "dueDate", "owner", "expectedCompletionDate"];

    public static OplImportWorkbook Read(Stream input)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml") ?? throw new PdmRuleException("未找到 OPL 工作表，请使用导出的文件或空白模板。");
        var book = archive.GetEntry("xl/workbook.xml");
        if (sheet.Length > MaxXmlBytes || archive.GetEntry("xl/sharedStrings.xml")?.Length > MaxXmlBytes || book?.Length > MaxXmlBytes)
            throw new PdmRuleException("Excel 工作表过大，请拆分后上传。");
        var uses1904Dates = false;
        if (book is not null)
        {
            using var bookStream = book.Open();
            uses1904Dates = (string?)XDocument.Load(bookStream).Root?.Element(Ns + "workbookPr")?.Attribute("date1904") is "1" or "true";
        }
        var strings = MaterialImportWorkbook.ReadSharedStrings(archive);
        using var stream = sheet.Open();
        var rows = XDocument.Load(stream).Descendants(Ns + "row").ToArray();
        Dictionary<string, int>? columns = null;
        string mainProject = "", subproject = "";
        var headerIndex = -1;
        for (var i = 0; i < Math.Min(12, rows.Length); i++)
        {
            var cells = MaterialImportWorkbook.ReadCells(rows[i], Ns, strings);
            foreach (var cell in cells)
            {
                if (cell.Value == "主项目号") mainProject = cells.GetValueOrDefault(cell.Key + 1, "");
                if (cell.Value == "子项目号") subproject = cells.GetValueOrDefault(cell.Key + 1, "");
            }
            if (!cells.ContainsValue(Headers["description"]) || !cells.ContainsValue(Headers["number"])) continue;
            columns = ImportFields.ToDictionary(field => field, field =>
            {
                var matches = cells.Where(cell => cell.Value == Headers[field]).Select(cell => cell.Key).ToArray();
                if (matches.Length > 1 || (matches.Length == 0 && field != "expectedCompletionDate"))
                    throw new PdmRuleException($"Excel 表头须包含一列「{Headers[field]}」，请使用 OPL 模板。");
                return matches.Length == 0 ? -1 : matches[0];
            });
            headerIndex = i;
            break;
        }
        if (columns is null) throw new PdmRuleException("未找到 OPL 表头，请使用导出的文件或空白模板。");

        var result = new List<OplImportRow>();
        var importColumns = columns.Values.Where(value => value >= 0).ToHashSet();
        for (var i = headerIndex + 1; i < rows.Length; i++)
        {
            var row = rows[i];
            var cells = MaterialImportWorkbook.ReadCells(row, Ns, strings);
            string Value(string field) => cells.GetValueOrDefault(columns[field], "");
            var hasFormula = row.Elements(Ns + "c").Any(cell => cell.Element(Ns + "f") is not null
                && importColumns.Contains(MaterialImportWorkbook.ColumnIndex((string?)cell.Attribute("r") ?? "")));
            if (!hasFormula && ImportFields.All(field => Value(field).Length == 0)) continue;
            var error = hasFormula ? "请将导入列中的公式转换为值。" : null;
            var due = ReadDate(Value("dueDate"), uses1904Dates, Headers["dueDate"], ref error);
            var expected = ReadDate(Value("expectedCompletionDate"), uses1904Dates, Headers["expectedCompletionDate"], ref error);
            result.Add(new((int?)row.Attribute("r") ?? i + 1, Value("number"), Value("project"), Value("priority"), Value("status"),
                Value("description"), Value("solution"), Value("owner"), due, expected, error));
        }
        if (result.Count == 0) throw new PdmRuleException("表格没有填写的问题，请填写数据行后上传。");
        return new(mainProject, subproject, result);
    }

    private static DateOnly? ReadDate(string value, bool uses1904Dates, string label, ref string? error)
    {
        if (value is "" or "—") return null;
        if (DateOnly.TryParseExact(value, ["yyyy-MM-dd", "yyyy/M/d", "yyyy/M/dd", "yyyy-M-d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var serial)
            && serial is >= 0 and <= 2957003 && (uses1904Dates || serial is > 0 and not 60))
            return new DateOnly(uses1904Dates ? 1904 : 1899, uses1904Dates ? 1 : 12, uses1904Dates ? 1 : 31)
                .AddDays(!uses1904Dates && serial > 60 ? serial - 1 : serial);
        error ??= $"{label}格式无效，请填写 YYYY-MM-DD。";
        return null;
    }

    private static Dictionary<string, string> ReadHeaders()
    {
        using var stream = typeof(ProjectOplWorkbook).Assembly.GetManifestResourceStream("OplWorkbookColumns.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }
}

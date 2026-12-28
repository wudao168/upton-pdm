using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectSpreadsheetPreview(string[] Sheets, int Sheet, IReadOnlyList<int> Columns,
    IReadOnlyList<ProjectSpreadsheetRow> Rows, int? PreviousRow, int? NextRow, int? PreviousColumn, int? NextColumn);
public sealed record ProjectSpreadsheetRow(int Number, IReadOnlyList<ProjectSpreadsheetCell?> Cells);
public sealed record ProjectSpreadsheetCell(string Text, int RowSpan = 1, int ColumnSpan = 1);

internal static partial class ProjectSpreadsheetReader
{
    internal const long MaximumFileBytes = 24 * 1024 * 1024;
    private const int MaximumPartBytes = 12 * 1024 * 1024;
    private const int MaximumRows = 1_048_576;
    private const int MaximumColumns = 16_384;
    private const int PageRows = 50;
    private const int PageColumns = 26;
    private const int MaximumCellLength = 2_048;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly record struct Address(int Row, int Column);
    private readonly record struct Merge(Address From, Address To);
    private sealed record FormattedNumber(string Pattern, bool Date = false, bool Time = false);

    private static readonly Dictionary<int, string> StandardNumbers = new()
    {
        [1] = "0", [2] = "0.00", [3] = "#,##0", [4] = "#,##0.00", [9] = "0%",
        [10] = "0.00%", [11] = "0.00E+00", [37] = "#,##0;(#,##0)",
        [38] = "#,##0;(#,##0)", [39] = "#,##0.00;(#,##0.00)", [40] = "#,##0.00;(#,##0.00)"
    };

    internal static ProjectSpreadsheetPreview Read(Stream content, int sheetIndex, int firstRow, int firstColumn, CancellationToken ct)
    {
        try
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > 4_096) throw new PdmRuleException("Excel 文件包含过多内容，无法在线预览。");
            var workbook = ReadPart(archive, "xl/workbook.xml") ?? throw InvalidWorkbook();
            var ns = workbook.Name.Namespace;
            var relationships = ReadPart(archive, "xl/_rels/workbook.xml.rels") ?? throw InvalidWorkbook();
            var sheets = (workbook.Element(ns + "sheets")?.Elements(ns + "sheet") ?? [])
                .Where(sheet => (string?)sheet.Attribute("state") is null or "visible")
                .Select(sheet => (Name: (string?)sheet.Attribute("name"),
                    Path: SheetPath(relationships, sheet.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "id")?.Value)))
                .Where(sheet => sheet.Path is not null && !string.IsNullOrWhiteSpace(sheet.Name)).ToArray();
            if (sheets.Length == 0) throw new PdmRuleException("此 Excel 文件没有可预览的工作表。");
            if (sheetIndex < 0 || sheetIndex >= sheets.Length || firstRow is < 1 or > MaximumRows || firstColumn is < 1 or > MaximumColumns)
                throw new PdmRuleException("工作表或预览页码无效。");
            var sheetRoot = ReadPart(archive, sheets[sheetIndex].Path!) ?? throw InvalidWorkbook();
            var sheetNs = sheetRoot.Name.Namespace;
            var hiddenColumns = HiddenColumns(sheetRoot, sheetNs);
            var hiddenRows = new HashSet<int>();
            var cells = new Dictionary<Address, XElement>();
            foreach (var row in sheetRoot.Element(sheetNs + "sheetData")?.Elements(sheetNs + "row") ?? [])
            {
                ct.ThrowIfCancellationRequested();
                if (Flag(row.Attribute("hidden")))
                {
                    if ((int?)row.Attribute("r") is int rowNumber) hiddenRows.Add(rowNumber);
                    foreach (var cell in row.Elements(sheetNs + "c"))
                        if (TryAddress((string?)cell.Attribute("r"), out var address)) hiddenRows.Add(address.Row);
                    continue;
                }
                foreach (var cell in row.Elements(sheetNs + "c"))
                    if (TryAddress((string?)cell.Attribute("r"), out var address) && !hiddenColumns[address.Column]
                        && (cell.Element(sheetNs + "v") is not null || cell.Element(sheetNs + "is") is not null || cell.Element(sheetNs + "f") is not null))
                        cells[address] = cell;
            }
            var merges = (sheetRoot.Element(sheetNs + "mergeCells")?.Elements(sheetNs + "mergeCell") ?? [])
                .Select(element => ParseMerge((string?)element.Attribute("ref"))).OfType<Merge>().ToArray();
            var finalRow = Math.Max(1, Math.Max(cells.Keys.Select(cell => cell.Row).DefaultIfEmpty(0).Max(),
                merges.Select(merge => merge.To.Row).DefaultIfEmpty(0).Max()));
            var finalColumn = Math.Max(1, Math.Max(cells.Keys.Select(cell => cell.Column).DefaultIfEmpty(0).Max(),
                merges.Select(merge => merge.To.Column).DefaultIfEmpty(0).Max()));
            var rowPage = ReadPage(firstRow, finalRow, PageRows, hiddenRows.Contains);
            var columnPage = ReadPage(firstColumn, finalColumn, PageColumns, index => hiddenColumns[index]);
            var stringsRoot = ReadPart(archive, "xl/sharedStrings.xml");
            var strings = stringsRoot?.Elements(stringsRoot.Name.Namespace + "si").Select(RichText).ToArray() ?? [];
            var formats = ReadFormats(ReadPart(archive, "xl/styles.xml"));
            var uses1904 = Flag(workbook.Element(ns + "workbookPr")?.Attribute("date1904"));
            string Text(Address address) => cells.TryGetValue(address, out var cell) && !hiddenRows.Contains(address.Row)
                ? FormatCell(cell, sheetNs, strings, formats, uses1904) : "";
            ct.ThrowIfCancellationRequested();
            var grid = rowPage.Indices.Select(row => columnPage.Indices
                .Select(column => (ProjectSpreadsheetCell?)new ProjectSpreadsheetCell(Text(new(row, column)))).ToArray()).ToArray();
            foreach (var merge in merges)
            {
                var rowStart = Array.FindIndex(rowPage.Indices, row => row >= merge.From.Row);
                var columnStart = Array.FindIndex(columnPage.Indices, column => column >= merge.From.Column);
                if (rowStart < 0 || columnStart < 0 || rowPage.Indices[rowStart] > merge.To.Row || columnPage.Indices[columnStart] > merge.To.Column)
                    continue;
                var rowEnd = Array.FindLastIndex(rowPage.Indices, row => row <= merge.To.Row);
                var columnEnd = Array.FindLastIndex(columnPage.Indices, column => column <= merge.To.Column);
                for (var row = rowStart; row <= rowEnd; row++)
                    for (var column = columnStart; column <= columnEnd; column++)
                        grid[row][column] = null;
                grid[rowStart][columnStart] = new(Text(merge.From), rowEnd - rowStart + 1, columnEnd - columnStart + 1);
            }
            return new(sheets.Select(sheet => sheet.Name!).ToArray(), sheetIndex, columnPage.Indices,
                grid.Select((cellsInRow, index) => new ProjectSpreadsheetRow(rowPage.Indices[index], cellsInRow)).ToArray(),
                rowPage.Previous, rowPage.Next, columnPage.Previous, columnPage.Next);
        }
        catch (Exception error) when (error is InvalidDataException or XmlException or FormatException or OverflowException)
        {
            throw InvalidWorkbook();
        }
    }

    private static PdmRuleException InvalidWorkbook() => new("无法预览此 Excel 文件。文件可能已加密、损坏或格式不正确。");

    private static XElement? ReadPart(ZipArchive archive, string path)
    {
        if (archive.GetEntry(path) is not { } part) return null;
        if (part.Length > MaximumPartBytes) throw new PdmRuleException("Excel 工作表或格式数据过大，无法在线预览。");
        using var stream = part.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumPartBytes
        });
        return XDocument.Load(reader).Root ?? throw InvalidWorkbook();
    }

    private static string? SheetPath(XElement relationships, string? id)
    {
        var ns = relationships.Name.Namespace;
        var relation = relationships.Elements(ns + "Relationship")
            .FirstOrDefault(item => id is not null && (string?)item.Attribute("Id") == id);
        if (relation is null || !((string?)relation.Attribute("Type") ?? "").EndsWith("/worksheet", StringComparison.Ordinal)
            || (string?)relation.Attribute("TargetMode") == "External") return null;
        var target = (string?)relation.Attribute("Target") ?? "";
        if (target.Length == 0 || target.Contains('\\') || target.Contains(':') || target.Split('/').Any(part => part is "." or ".."))
            return null;
        return target.StartsWith('/') ? target[1..] : "xl/" + target;
    }

    private static bool Flag(XAttribute? attribute) => attribute?.Value is "1" or "true";

    private static bool[] HiddenColumns(XElement sheet, XNamespace ns)
    {
        var hidden = new bool[MaximumColumns + 1];
        foreach (var column in sheet.Element(ns + "cols")?.Elements(ns + "col") ?? [])
        {
            var first = (int?)column.Attribute("min") ?? 0;
            var last = (int?)column.Attribute("max") ?? 0;
            if (first > 0 && last >= first && last <= MaximumColumns)
                Array.Fill(hidden, Flag(column.Attribute("hidden")), first, last - first + 1);
        }
        return hidden;
    }

    private static (int[] Indices, int? Previous, int? Next) ReadPage(int start, int end, int count, Func<int, bool> hidden)
    {
        var indices = Enumerable.Range(start, Math.Max(0, end - start + 1)).Where(index => !hidden(index)).Take(count + 1).ToArray();
        var previous = 0;
        for (int index = Math.Min(start - 1, end), found = 0; index > 0 && found < count; index--)
        {
            if (hidden(index)) continue;
            previous = index;
            found++;
        }
        return (indices.Take(count).ToArray(), previous > 0 ? previous : null, indices.Length > count ? indices[count] : null);
    }

    private static Merge? ParseMerge(string? range)
    {
        var ends = range?.Split(':');
        return ends is { Length: 2 } && TryAddress(ends[0], out var from) && TryAddress(ends[1], out var to)
            && from.Row <= to.Row && from.Column <= to.Column ? new(from, to) : null;
    }

    private static bool TryAddress(string? reference, out Address address)
    {
        var value = reference.AsSpan();
        var column = 0;
        var index = 0;
        while (index < value.Length && value[index] is >= 'A' and <= 'Z')
        {
            column = column * 26 + value[index++] - 'A' + 1;
            if (column > MaximumColumns) break;
        }
        if (column is >= 1 and <= MaximumColumns
            && int.TryParse(value[index..], NumberStyles.None, Invariant, out var row) && row is >= 1 and <= MaximumRows)
        {
            address = new(row, column);
            return true;
        }
        address = default;
        return false;
    }

    private static string RichText(XElement element)
    {
        var ns = element.Name.Namespace;
        return string.Concat(element.Elements(ns + "t").Concat(element.Elements(ns + "r").Elements(ns + "t")).Select(text => text.Value));
    }

    private static FormattedNumber[] ReadFormats(XElement? styles)
    {
        if (styles is null) return [];
        var ns = styles.Name.Namespace;
        var custom = (styles.Element(ns + "numFmts")?.Elements(ns + "numFmt") ?? [])
            .GroupBy(item => (int?)item.Attribute("numFmtId") ?? -1)
            .ToDictionary(group => group.Key, group => (string?)group.First().Attribute("formatCode") ?? "");
        return (styles.Element(ns + "cellXfs")?.Elements(ns + "xf") ?? [])
            .Select(item => (int?)item.Attribute("numFmtId") ?? 0).Select(id =>
            {
                if (StandardNumbers.TryGetValue(id, out var number)) return new FormattedNumber(number);
                if (id is >= 14 and <= 22 or >= 27 and <= 36 or >= 45 and <= 47 or >= 50 and <= 58)
                    return new("", Date: id is <= 17 or 22 or >= 27 and <= 36 or >= 50 and <= 58, Time: id is >= 18 and <= 22 or >= 45 and <= 47);
                var pattern = custom.GetValueOrDefault(id, "");
                if (pattern.Length > 128) return new("");
                var tokens = FormatLiterals().Replace(pattern.ToLowerInvariant(), "");
                var time = tokens.Contains('h') || tokens.Contains('s');
                var date = tokens.Contains('y') || tokens.Contains('d') || (tokens.Contains('m') && !time);
                return new(NumericPattern().IsMatch(pattern) ? pattern : "", date, time);
            }).ToArray();
    }

    private static string FormatCell(XElement cell, XNamespace ns, string[] strings, FormattedNumber[] formats, bool uses1904)
    {
        var value = cell.Element(ns + "v")?.Value ?? "";
        var type = (string?)cell.Attribute("t");
        if (type == "s") value = int.TryParse(value, out var index) && index >= 0 && index < strings.Length ? strings[index] : "";
        else if (type == "inlineStr") value = cell.Element(ns + "is") is { } inline ? RichText(inline) : "";
        else if (type == "b") value = value == "1" ? "TRUE" : "FALSE";
        else if ((type is null or "n") && double.TryParse(value, NumberStyles.Float, Invariant, out var number)
            && double.IsFinite(number) && (int?)cell.Attribute("s") is int style && style >= 0 && style < formats.Length)
        {
            var format = formats[style];
            if ((format.Date || format.Time) && number >= 0 && number < 2_950_000)
            {
                if (format.Date && !uses1904 && Math.Floor(number) == 60)
                    value = format.Time ? "1900-02-29 " + DateTime.FromOADate(number).ToString("HH:mm:ss", Invariant) : "1900-02-29";
                else
                {
                    var origin = uses1904 ? 1462 : number < 60 ? 1 : 0;
                    var date = DateTime.FromOADate(number + origin);
                    value = date.ToString(format.Date ? format.Time ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd" : "HH:mm:ss", Invariant);
                }
            }
            else if (format.Pattern.Length > 0) value = number.ToString(format.Pattern, Invariant);
        }
        return value.Length <= MaximumCellLength ? value : value[..MaximumCellLength] + "…";
    }

    [GeneratedRegex("\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", RegexOptions.CultureInvariant)]
    private static partial Regex FormatLiterals();
    [GeneratedRegex("^[0#.,%Ee+;() -]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericPattern();
}

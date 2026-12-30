using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public static class U9MaterialDifferenceWorkbook
{
    private const string Title = "料品对账差异";
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly (string Label, int Width)[] Columns =
    [
        ("分类", 14), ("物料编码", 23), ("差异类型", 26), ("核对说明", 65),
        ("核对时间（北京时间）", 26), ("企业", 12), ("组织", 12), ("本轮分类状态", 19)
    ];

    public static byte[] Write(U9MaterialFullSyncRun run, IReadOnlyList<U9MaterialDifference> rows,
        DateTimeOffset now, string actorName, CancellationToken ct)
    {
        if (rows.Count > 1_048_569) throw new PdmRuleException("差异过多，请缩小分类范围后分次对账导出。");
        var results = run.CategoryResults.ToDictionary(x => x.CategoryCode, StringComparer.OrdinalIgnoreCase);
        var at = now.ToOffset(TimeSpan.FromHours(8));
        var metadata = new ProjectWorkbookMetadata(Title, "UPTON 阿普顿", "本轮所选分类的现存差异",
            "对账方式", run.Progress?.IsFull == false ? "增量" : "全量", at,
            [new("差异记录", rows.Count.ToString()), new("分类数", run.CategoryCount.ToString()),
             new("失败分类", run.FailedCategoryCount.ToString()), new("跳过", run.SkippedCount.ToString())],
            actorName, "按实际核对时间列示。未完成的分类可能包含历史差异，未返回不代表已删除。");
        var sheet = new XElement(Ns + "worksheet",
            new XElement(Ns + "cols", Columns.Select((col, i) => new XElement(Ns + "col",
                new XAttribute("min", i + 1), new XAttribute("max", i + 1), new XAttribute("width", col.Width),
                new XAttribute("customWidth", 1)))),
            new XElement(Ns + "sheetData", new XElement(Ns + "row", new XAttribute("r", 1),
                Columns.Select((col, i) => new XElement(Ns + "c", new XAttribute("r", $"{(char)('A'+i)}1"),
                    new XAttribute("t", "inlineStr"), new XElement(Ns + "is", new XElement(Ns + "t", col.Label)))))),
            new XElement(Ns + "autoFilter", new XAttribute("ref", $"A1:H{rows.Count + 1}")));
        // Apply the shared print layout once. Stream the body instead of holding hundreds of thousands of XML rows.
        var template = ProjectWorkbookHeader.Apply(ProjectFileFormWorkbook.Package(Title, sheet), metadata);
        using var input = new ZipArchive(new MemoryStream(template), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, true))
        foreach (var entry in input.Entries)
        {
            using var source = entry.Open();
            using var target = archive.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
            if (entry.FullName != "xl/worksheets/sheet1.xml") { source.CopyTo(target); continue; }
            using var reader = XmlReader.Create(source);
            using var writer = XmlWriter.Create(target);
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "sheetData")
                {
                    var n = 7;
                    foreach (var row in rows.OrderBy(r => r.Category, StringComparer.Ordinal).ThenBy(r => r.Code, StringComparer.Ordinal))
                    {
                        ct.ThrowIfCancellationRequested();
                        var category = results.GetValueOrDefault(row.Category);
                        var status = category is not { Succeeded: true } ? "未完成" : category.SkippedCount > 0 ? "有跳过" : "已完成";
                        writer.WriteStartElement("row", Ns.NamespaceName);
                        writer.WriteAttributeString("r", (++n).ToString());
                        int i = 0;
                        foreach (var value in new[] { row.Category, row.Code, row.Issue, row.Details,
                            row.CheckedAt?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),
                            category?.EnterpriseCode, category?.OrganizationCode, status })
                        {
                            writer.WriteStartElement("c", Ns.NamespaceName);
                            writer.WriteAttributeString("r", $"{(char)('A'+i++)}{n}");
                            writer.WriteAttributeString("t","inlineStr");
                            writer.WriteStartElement("is", Ns.NamespaceName);
                            writer.WriteElementString("t", Ns.NamespaceName, value ?? "—");
                            writer.WriteEndElement();
                            writer.WriteEndElement();
                        }
                        writer.WriteEndElement();
                    }
                }
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "worksheet" or "sheetData")
                {
                    writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
                    writer.WriteAttributes(reader, false);
                    reader.Read();
                }
                else if (reader.NodeType == XmlNodeType.EndElement) { writer.WriteEndElement(); reader.Read(); }
                else writer.WriteNode(reader, true);
            }
        }
        return output.ToArray();
    }
}

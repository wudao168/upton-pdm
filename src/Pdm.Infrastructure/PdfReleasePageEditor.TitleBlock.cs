using System.Runtime.InteropServices;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using Upton.Pdm.Domain;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

internal static partial class PdfReleasePageEditor
{
    private sealed record FillCell(int Page, double PageHeight, string Name, string Value, Box Bounds, Item[] Contents,
        Text? PreservedLabel = null);

    private static bool IsMaterialField(string key) =>
        PdfTitleBlockFields.MaterialCopyRequired.Contains(key) || key is "name" or "specification" or "wearPart" or "weight";

    internal static void ValidateMaterialCopyValues(IReadOnlyDictionary<string, string> values)
    {
        foreach (var key in PdfTitleBlockFields.MaterialCopyRequired.Union(values.Keys.Where(IsMaterialField)))
            if (string.IsNullOrWhiteSpace(values.GetValueOrDefault(key)))
                throw new PdmRuleException($"物料副本缺少“{PdfTitleBlockFields.Get(key).Name}”，请核对发布快照后重新生成PDF。");
    }

    private static IReadOnlyList<FillCell> LocateTitleCells(nint page, int index, IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string>? drawingLabels, bool strictMaterialCopy, List<string>? missing = null, bool readBack = false,
        string? replacedCode = null, bool requireRevision = false)
    {
        if (page == 0) throw new PdmRuleException($"PDF第{index + 1}页无法读取，请重新转换后重试。");
        var protectedLabels = PdfTitleBlockFields.All.SelectMany(field => field.Labels)
            .Concat(drawingLabels?.Values ?? []).Select(PdfTitleBlockFields.NormalizeLabel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (strictMaterialCopy) protectedLabels.UnionWith(["图号", "DRAWINGNUMBER"]);
        if (Native.FPDFPage_GetRotation(page) != 0) throw new PdmRuleException($"PDF第{index + 1}页存在旋转设置，无法可靠填写标题栏。");
        var items = ReadItems(page);
        var lines = ReadLines(items);
        var height = Native.FPDF_GetPageHeightF(page);
        var logo = items.Where(item => item.Type == 1 && item.Value.Contains("UPTON", StringComparison.OrdinalIgnoreCase)
            && item.Value.Contains("Automation Systems", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (logo.Length != 1) throw new PdmRuleException($"PDF第{index + 1}页未唯一识别到UPTON图框，无法填写属性。");
        // 只在原有标题栏搜索范围内拼接分段标签，避免把整张图的尺寸标注两两比较。
        var left = Native.FPDF_GetPageWidthF(page) * .45;
        var top = logo[0].Bounds.Top + 45;
        var titleItems = items.Where(item => item.Type == 1 && item.Bounds.Left >= left && item.Bounds.Top <= top).ToArray();
        var labels = LabelTexts(titleItems);
        var cells = new List<FillCell>();
        foreach (var (key, value) in values)
        {
            var field = PdfTitleBlockFields.Get(key);
            var fieldLabels = drawingLabels?.TryGetValue(key, out var mappedLabel) == true ? new[] { mappedLabel } : field.Labels;
            // 默认映射也须先识别模板里的“料号”，不能误用旁边的空格。
            if (strictMaterialCopy && key == "materialCode" && PdfTitleBlockFields.NormalizeLabel(fieldLabels[0]) == PdfTitleBlockFields.DefaultLabel(key))
                fieldLabels = field.Labels;
            var expected = fieldLabels.Select(PdfTitleBlockFields.NormalizeLabel).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches = labels.Where(text => expected.Contains(PdfTitleBlockFields.NormalizeLabel(text.Value))).ToArray();
            var joined = matches.Length == 0 && !readBack ? FindJoinedTitleField(page, index, field.Name, fieldLabels, titleItems, lines) : null;
            if (strictMaterialCopy && (expected.Contains("图号") || expected.Contains("DRAWINGNUMBER")))
                throw new PdmRuleException($"PDF第{index + 1}页“{field.Name}”不能使用原图号格，请核对图框标签。");
            // 只有默认的物料编码标签缺失时，才尝试用旧版图框预留的无标签空格。自定义映射按指定标签严格匹配。
            var reservedCodeCell = strictMaterialCopy && key == "materialCode" && matches.Length == 0 && joined is null
                && expected.Contains(PdfTitleBlockFields.DefaultLabel(key));
            if (matches.Length == 0 && joined is null && !(strictMaterialCopy && (IsMaterialField(key) || requireRevision && key == "revision")))
            {
                missing?.Add($"第{index + 1}页 {field.Name}（{string.Join("／", fieldLabels)}）");
                continue;
            }
            if (!reservedCodeCell && joined is null && matches.Length != 1) throw new PdmRuleException($"PDF第{index + 1}页未唯一找到“{field.Name}”图框格（标签：{string.Join("／", fieldLabels)}），请核对图框标签及格线后重试。");
            var cell = joined?.ValueCell ?? (reservedCodeCell ? ReservedMaterialCodeCell(index, labels, lines)
                : LabeledValueCell(index, field.Name, matches[0].Bounds, lines));
            if (cell.Width < 8 || cell.Height < 8 || cells.Any(c => c.Page == index && c.Bounds.Overlaps(cell)))
                throw new PdmRuleException($"PDF第{index + 1}页“{field.Name}”填写区域不明确，请检查图框格线。");
            var inner = new Box(cell.Left + 1, cell.Bottom + 1, cell.Right - 1, cell.Top - 1);
            var contents = items.Where(item => item.Bounds.Overlaps(cell)
                && (item.Type is 1 or 3 || strictMaterialCopy && (item.Type != 2 || Inside(item.Bounds, inner)))).ToArray();
            if (reservedCodeCell && !readBack && contents.Length != 0
                && (string.IsNullOrWhiteSpace(replacedCode) || string.Concat(contents.Select(item => item.Value)).TrimEnd(' ') != replacedCode))
                throw new PdmRuleException($"PDF第{index + 1}页“设计”左侧的物料编码预留格已有内容，已停止填写，请核对原图。");
            foreach (var item in contents)
            {
                if (item.Handle == joined?.Item.Handle) continue;
                if (item.Type != 1 || !Inside(item.Bounds, cell) || protectedLabels.Contains(PdfTitleBlockFields.NormalizeLabel(item.Value))
                    || labels.Any(text => text.Bounds == item.Bounds
                    && protectedLabels.Contains(PdfTitleBlockFields.NormalizeLabel(text.Value))))
                    throw new PdmRuleException($"PDF第{index + 1}页“{field.Name}”区域包含其他图文，已停止填写，请检查图框。");
            }
            if (lines.Any(line => Crosses(inner, line)))
                throw new PdmRuleException($"PDF第{index + 1}页“{field.Name}”区域存在内部格线，无法安全填写。");
            cells.Add(new(index, height, field.Name, value, cell, contents, joined?.Label));
        }
        return cells;
    }

    private static Box LabeledValueCell(int index, string name, Box label, IReadOnlyList<Line> lines)
    {
        try
        {
            var labelBox = CellAround(label, lines);
            // 部分旧UPTON图框的重量标签与数值共用一格。
            return labelBox.Width >= 85 && label.Left - labelBox.Left < 12 && labelBox.Right - label.Right > 28
                ? new Box(label.Right + 4, labelBox.Bottom, labelBox.Right, labelBox.Top)
                : CellAround(new(labelBox.Right + 2, labelBox.Bottom + 2, labelBox.Right + 3, labelBox.Top - 2), lines);
        }
        catch (PdmRuleException)
        {
            throw new PdmRuleException($"PDF第{index + 1}页“{name}”格线无法闭合定位，请检查图框。");
        }
    }

    private static Box ReservedMaterialCodeCell(int index, IReadOnlyList<Text> labels, IReadOnlyList<Line> lines)
    {
        PdmRuleException Missing() => new($"PDF第{index + 1}页无法唯一定位物料编码格，请检查物料编码标签或“设计”左侧的预留空格。");
        Box Locate(string key)
        {
            var names = PdfTitleBlockFields.Get(key).Labels;
            var matches = labels.Where(text => names.Contains(PdfTitleBlockFields.NormalizeLabel(text.Value))).ToArray();
            if (matches.Length != 1) throw Missing();
            return CellAround(matches[0].Bounds, lines);
        }

        try
        {
            // 预留格与设计、材质同排，紧贴设计左边且四边完整。不能仅凭空白或页上坐标猜测。
            var design = Locate("designer");
            var material = Locate("material");
            var cell = CellAround(new(design.Left - 3, design.Bottom + 2, design.Left - 2, design.Top - 2), lines);
            const double tolerance = .6;
            bool Same(double a, double b) => Math.Abs(a - b) <= tolerance;
            bool Vertical(double x) => lines.Any(line => Same(line.X1, x) && Same(line.X2, x)
                && Math.Min(line.Y1, line.Y2) <= cell.Bottom + tolerance && Math.Max(line.Y1, line.Y2) >= cell.Top - tolerance);
            bool Horizontal(double y) => lines.Any(line => Same(line.Y1, y) && Same(line.Y2, y)
                && Math.Min(line.X1, line.X2) <= cell.Left + tolerance && Math.Max(line.X1, line.X2) >= cell.Right - tolerance);
            if (!Same(cell.Right, design.Left) || !Same(cell.Top, design.Top) || !Same(cell.Bottom, design.Bottom)
                || material.Left <= design.Right || !Same(material.Top, design.Top) || !Same(material.Bottom, design.Bottom)
                || !Vertical(cell.Left) || !Vertical(cell.Right) || !Horizontal(cell.Top) || !Horizontal(cell.Bottom))
                throw Missing();
            return cell;
        }
        catch (PdmRuleException) { throw Missing(); }
    }

    // 重开最终交付文件，逐页按图框重新定位。其他区域的同名文字不能证明目标格已写入。
    internal static void VerifyMaterialCopy(string path, IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string>? drawingLabels, CancellationToken cancellationToken = default, bool requireRevision = false)
    {
        if (requireRevision && string.IsNullOrWhiteSpace(values.GetValueOrDefault("revision")))
            throw new PdmRuleException("关联生产图缺少冻结版本，禁止下发。");
        var fields = values.Where(pair => IsMaterialField(pair.Key) || pair.Key == "revision").ToDictionary();
        Init();
        // 生产发布暂存目录叠加哈希及料号后可能超过原生文件 API 的路径长度限制。
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = File.ReadAllBytes(path);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        nint document = 0;
        try
        {
            document = Native.FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (nuint)bytes.Length, null);
            if (document == 0) throw new PdmRuleException("物料副本的PDF无法复核，请重新生成。");
            var count = Native.FPDF_GetPageCount(document);
            if (count < 1) throw new PdmRuleException("物料副本的PDF缺少图页，请重新生成。");
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = Native.FPDF_LoadPage(document, index);
                try
                {
                    foreach (var cell in LocateTitleCells(page, index, fields, drawingLabels, true, readBack: true, requireRevision: requireRevision))
                    {
                        // PDFium 有时会在同一行相邻文本对象之间补一个分隔空格（例如“40Cr ”）。
                        // 仅容许整个格子末尾多出的这一个空格，保留工艺内部空格、大小写及全部字符。
                        var text = string.Concat(cell.Contents.Select(item => item.Value));
                        var expected = cell.Value.Replace("\r", "").Replace("\n", "");
                        if (text != expected && text != expected + " ")
                            throw new PdmRuleException($"PDF第{index + 1}页“{cell.Name}”与冻结物料不一致，已停止下发，请核对图框及字体。");
                    }
                }
                finally { if (page != 0) Native.FPDF_ClosePage(page); }
            }
        }
        finally
        {
            if (document != 0) Native.FPDF_CloseDocument(document);
            pin.Free();
        }
    }

    internal static IReadOnlyList<string> FillTitleBlock(string input, string output, IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string>? drawingLabels = null, bool strictMaterialCopy = false,
        CancellationToken cancellationToken = default, string? replacedCode = null, bool requireRevision = false)
    {
        Init();
        // 保留SolidWorks跨内容流共享的字体、线型与绘图状态。
        using var joined = new MemoryStream();
        using (var original = PdfReader.Open(input, PdfDocumentOpenMode.Modify))
        {
            foreach (var page in original.Pages)
                if (page.Contents.Elements.Count > 1)
                {
                    var content = page.Contents.CreateSingleContent().Stream.Value;
                    page.Contents.Elements.Clear();
                    page.Contents.AppendContent().CreateStream(content);
                }
            original.Save(joined, false);
        }
        var bytes = joined.ToArray();
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var document = Native.FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (nuint)bytes.Length, null);
        if (document == 0) { pin.Free(); throw new PdmRuleException("PDF标题栏无法读取，请重新转换后重试。"); }
        var cells = new List<FillCell>();
        var missing = new List<string>();
        try
        {
            for (var index = 0; index < Native.FPDF_GetPageCount(document); index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = Native.FPDF_LoadPage(document, index);
                try
                {
                    var pageCells = LocateTitleCells(page, index, values, drawingLabels, strictMaterialCopy, missing, replacedCode: replacedCode, requireRevision: requireRevision);
                    cells.AddRange(pageCells);
                    foreach (var item in pageCells.SelectMany(cell => cell.Contents).DistinctBy(item => item.Handle))
                    {
                        if (Native.FPDFPage_RemoveObject(page, item.Handle) == 0) throw new PdmRuleException("PDF旧属性无法清理，请重新转换后重试。");
                        Native.FPDFPageObj_Destroy(item.Handle);
                    }
                    if (Native.FPDFPage_GenerateContent(page) == 0) throw new PdmRuleException("PDF标题栏整理失败，请重新转换后重试。");
                }
                finally { if (page != 0) Native.FPDF_ClosePage(page); }
            }
            using var stream = File.Create(output);
            Native.WriteBlock callback = (_, data, size) =>
            {
                try { var buffer = new byte[size]; Marshal.Copy(data, buffer, 0, buffer.Length); stream.Write(buffer); return 1; }
                catch { return 0; }
            };
            var writer = new Native.FileWriter { Version = 1, WriteBlock = callback };
            if (Native.FPDF_SaveAsCopy(document, ref writer, 2) == 0) throw new PdmRuleException("PDF标题栏保存失败，请检查存储权限后重试。");
            GC.KeepAlive(callback);
        }
        finally { Native.FPDF_CloseDocument(document); pin.Free(); }

        using var pdf = PdfReader.Open(output, PdfDocumentOpenMode.Modify);
        foreach (var pageCells in cells.GroupBy(cell => cell.Page))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = pdf.Pages[pageCells.Key];
            // PDFium 重新生成的页面可能保留作用于整个页面的坐标变换。
            // 结束原图的绘图状态，标题栏回填统一使用页面坐标。
            var original = page.Contents.CreateSingleContent().Stream.Value;
            var isolated = new byte[original.Length + 5];
            isolated[0] = (byte)'q';
            isolated[1] = (byte)'\n';
            Buffer.BlockCopy(original, 0, isolated, 2, original.Length);
            isolated[isolated.Length - 3] = (byte)'\n';
            isolated[isolated.Length - 2] = (byte)'Q';
            isolated[isolated.Length - 1] = (byte)'\n';
            page.Contents.Elements.Clear();
            page.Contents.AppendContent().CreateStream(isolated);
            using var graphics = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            foreach (var cell in pageCells)
            {
                if (cell.PreservedLabel is { } label)
                    DrawCell(graphics, cell with { Value = label.Value, Bounds = label.Bounds });
                DrawCell(graphics, cell);
            }
        }
        pdf.Save(output);
        return missing;
    }

    private static void DrawCell(XGraphics graphics, FillCell cell)
    {
        for (var size = 8.5; size >= 5.5; size -= .5)
        {
            var font = new XFont("UPLM-YaHei", size);
            var rows = new List<string>();
            var row = "";
            foreach (var character in cell.Value.Replace("\r", ""))
            {
                if (character == '\n') { rows.Add(row); row = ""; continue; }
                if (graphics.MeasureString(row + character, font).Width > cell.Bounds.Width - 5)
                { rows.Add(row); row = ""; }
                row += character;
            }
            rows.Add(row);
            if (rows.Any(text => graphics.MeasureString(text, font).Width > cell.Bounds.Width - 5)
                || rows.Count * size * 1.35 > cell.Bounds.Height - 3) continue;
            var first = cell.PageHeight - cell.Bounds.Top + (cell.Bounds.Height - rows.Count * size * 1.35) / 2;
            for (var index = 0; index < rows.Count; index++)
                graphics.DrawString(rows[index], font, XBrushes.Black,
                    new XRect(cell.Bounds.Left + 2.5, first + index * size * 1.35, cell.Bounds.Width - 5, size * 1.35), XStringFormats.TopCenter);
            return;
        }
        throw new PdmRuleException($"PDF第{cell.Page + 1}页“{cell.Name}”内容超出图框格，请扩大对应格后重试；系统不会截断内容。");
    }


    private static bool Inside(Box inner, Box outer) => inner.Left >= outer.Left - .6 && inner.Right <= outer.Right + .6
        && inner.Bottom >= outer.Bottom - .6 && inner.Top <= outer.Top + .6;

    private static List<Text> LabelTexts(IEnumerable<Item> source)
    {
        var items = source.OrderByDescending(item => item.Bounds.Bottom).ThenBy(item => item.Bounds.Left).ToArray();
        var result = items.Select(item => new Text(item.Value, item.Bounds)).ToList();
        foreach (var item in items)
        {
            var next = items.Where(other => other.Handle != item.Handle && Math.Abs(other.Bounds.Bottom - item.Bounds.Bottom) < 1.5
                && other.Bounds.Left > item.Bounds.Left).OrderBy(other => other.Bounds.Left).ToArray();
            var text = item.Value; var bounds = item.Bounds;
            foreach (var other in next)
            {
                if (other.Bounds.Left - bounds.Right > 3) break;
                text += other.Value;
                bounds = new(bounds.Left, Math.Min(bounds.Bottom, other.Bounds.Bottom), other.Bounds.Right, Math.Max(bounds.Top, other.Bounds.Top));
                result.Add(new(text, bounds));
            }
        }
        return result.Distinct().ToList();
    }

    private static Box CellAround(Box text, IReadOnlyList<Line> lines)
    {
        var x = (text.Left + text.Right) / 2; var y = (text.Bottom + text.Top) / 2;
        var verticals = lines.Where(line => Math.Abs(line.X1 - line.X2) < .1
            && Math.Min(line.Y1, line.Y2) < y && Math.Max(line.Y1, line.Y2) > y).ToArray();
        var horizontals = lines.Where(line => Math.Abs(line.Y1 - line.Y2) < .1
            && Math.Min(line.X1, line.X2) < x && Math.Max(line.X1, line.X2) > x).ToArray();
        var left = verticals.Where(l => l.X1 < text.Left).Select(l => l.X1).DefaultIfEmpty(double.NaN).Max();
        var right = verticals.Where(l => l.X1 > text.Right).Select(l => l.X1).DefaultIfEmpty(double.NaN).Min();
        var bottom = horizontals.Where(l => l.Y1 < text.Bottom).Select(l => l.Y1).DefaultIfEmpty(double.NaN).Max();
        var top = horizontals.Where(l => l.Y1 > text.Top).Select(l => l.Y1).DefaultIfEmpty(double.NaN).Min();
        if (!double.IsFinite(left + right + bottom + top)) throw new PdmRuleException("PDF标题栏格线无法闭合定位，请检查属性标签周围的图框格线。");
        return new(left, bottom, right, top);
    }
}

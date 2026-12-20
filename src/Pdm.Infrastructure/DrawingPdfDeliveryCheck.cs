using PdfSharp.Pdf.IO;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class DrawingPdfDeliveryCheck
{
    private const double PointsPerMm = 72d / 25.4d;
    private const double BoundaryTolerancePoints = 1;

    internal sealed record Page(double WidthMm, double HeightMm, int Rotation, double[] Crop, bool HasContent);
    internal sealed record Report(Page[] Pages, bool NativePagesVerified, string[] Findings);

    internal static Report Read(string path, string drawingNumber, DrawingDeliveryEvidence? evidence,
        Report? beforeStamp = null)
    {
        try
        {
            using var document = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            if (document.PageCount == 0) throw Issue(drawingNumber, "PDF 没有可读图页。");
            var pages = new Page[document.PageCount];
            var findings = new List<string>();
            for (var i = 0; i < document.PageCount; i++)
            {
                var page = document.Pages[i];
                var media = page.MediaBoxReadOnly;
                var crop = page.EffectiveCropBoxReadOnly;
                var rotation = (page.Rotate % 360 + 360) % 360;
                if (!double.IsFinite(media.Width) || !double.IsFinite(media.Height) || media.Width <= 0 ||
                    media.Height <= 0 || rotation % 90 != 0)
                    throw Issue(drawingNumber, $"PDF 第 {i + 1} 页的纸幅或方向无法核实。");
                if (!double.IsFinite(crop.Width) || !double.IsFinite(crop.Height) || crop.Width <= 0 || crop.Height <= 0)
                    throw Issue(drawingNumber, $"PDF 第 {i + 1} 页的有效输出范围无效。");
                if (crop.X1 > media.X1 + BoundaryTolerancePoints || crop.Y1 > media.Y1 + BoundaryTolerancePoints ||
                    crop.X2 < media.X2 - BoundaryTolerancePoints || crop.Y2 < media.Y2 - BoundaryTolerancePoints)
                    findings.Add($"第 {i + 1} 页裁切框小于纸幅，请检查图框和边缘标注。");
                var swapped = rotation is 90 or 270;
                var ink = page.Contents.Elements.Count > 0;
                if (!ink) throw Issue(drawingNumber, $"PDF 第 {i + 1} 页没有图面内容。");
                pages[i] = new((swapped ? media.Height : media.Width) / PointsPerMm,
                    (swapped ? media.Width : media.Height) / PointsPerMm, rotation,
                    [crop.X1, crop.Y1, crop.X2, crop.Y2], ink);
            }
            var expected = evidence?.Schema == 1 ? evidence.Sheets : null;
            var verified = expected is { Length: > 0 } &&
                expected.All(s => s != null && !string.IsNullOrWhiteSpace(s.Name) &&
                    double.IsFinite(s.WidthMm) && double.IsFinite(s.HeightMm) && s.WidthMm > 0 && s.HeightMm > 0) &&
                expected.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == expected.Length;
            if (verified && expected is not null)
            {
                if (expected.Length != pages.Length)
                    throw Issue(drawingNumber, $"PDF 有 {pages.Length} 页，原生工程图有 {expected.Length} 页。");
                for (var i = 0; i < pages.Length; i++)
                {
                    if (!SameSize(pages[i].WidthMm, expected[i].WidthMm) || !SameSize(pages[i].HeightMm, expected[i].HeightMm))
                        throw Issue(drawingNumber, $"PDF 第 {i + 1} 页与原生图页「{expected[i].Name}」的纸幅或方向不一致。");
                }
            }
            else findings.Add("缺少可核实的原生图页清单，请核对页数、顺序及纸幅。");
            if (beforeStamp != null)
            {
                if (beforeStamp.Pages.Length != pages.Length)
                    throw Issue(drawingNumber, "加盖发布标识后图页数量发生变化。");
                for (var i = 0; i < pages.Length; i++)
                {
                    var before = beforeStamp.Pages[i];
                    var after = pages[i];
                    if (!SameSize(before.WidthMm, after.WidthMm) || !SameSize(before.HeightMm, after.HeightMm) ||
                        before.Rotation != after.Rotation || before.Crop.Zip(after.Crop).Any(p =>
                            Math.Abs(p.First - p.Second) > BoundaryTolerancePoints))
                        throw Issue(drawingNumber, $"加盖发布标识后第 {i + 1} 页的纸幅、方向或裁切范围发生变化。");
                }
            }
            return new(pages, verified, findings.ToArray());
        }
        catch (PdmRuleException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            PdfReaderException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Trace.TraceWarning("PDF 交付回读 {0} · {1}", drawingNumber, error);
            throw Issue(drawingNumber, "PDF 无法完整读回，请核对转换文件后重试。");
        }
    }

    private static bool SameSize(double a, double b) => Math.Abs(a - b) * PointsPerMm <= BoundaryTolerancePoints;
    private static PdmRuleException Issue(string drawing, string explanation) =>
        new($"图档「{drawing}」 · {explanation}");
}
